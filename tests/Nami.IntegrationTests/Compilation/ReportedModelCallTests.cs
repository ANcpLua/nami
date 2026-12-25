using System.Diagnostics;
using Nami.Instrumentation;

namespace Nami.IntegrationTests.Compilation;

/// <summary>
///     Unit tests for <see cref="ReportedModelCall.Covers" />: ensures outer model-call suppression applies only
///     when the current activity belongs to the same call flow and never suppresses an unrelated fresh root trace
///     or a tool-initiated call.
/// </summary>
[TestClass]
[TestCategory("Compiler")]
public sealed class ReportedModelCallTests
{
    [TestMethod]
    public void Covers_WhenOuterHasNoActivity_AndInnerStartsFreshRootActivity_ReturnsFalse()
    {
        var previous = Activity.Current;
        using var source = new ActivitySource($"ReportedModelCallTests.{Guid.NewGuid():N}");
        using var listener = ListenTo(source.Name);
        var gate = new TestGate();
        try
        {
            Activity.Current = null;
            var call = new ReportedModelCall(null);
            call.Enter();
            try
            {
                // Outer had _around == null; inner begins an unrelated fresh root trace.
                using var freshRoot = source.StartActivity("fresh-root");
                Assert.IsNotNull(freshRoot);
                Assert.IsNull(freshRoot.Parent);
                Assert.IsFalse(ReportedModelCall.Covers(gate),
                    "An outer ReportedModelCall with no activity must not suppress an unrelated fresh root trace.");
            }
            finally
            {
                call.End();
            }
        }
        finally
        {
            Activity.Current = previous;
        }
    }

    [TestMethod]
    public void Covers_WhenNeitherOuterNorInnerHasActivity_ReturnsTrue()
    {
        var previous = Activity.Current;
        var gate = new TestGate();
        try
        {
            Activity.Current = null;
            var call = new ReportedModelCall(null);
            call.Enter();
            try
            {
                Assert.IsTrue(ReportedModelCall.Covers(gate));
            }
            finally
            {
                call.End();
            }
        }
        finally
        {
            Activity.Current = previous;
        }
    }

    [TestMethod]
    public void Covers_WhenOuterHasActivity_TracksAncestryToolBoundaryAndDetachedTraces()
    {
        var previous = Activity.Current;
        using var source = new ActivitySource($"ReportedModelCallTests.{Guid.NewGuid():N}");
        using var listener = ListenTo(source.Name);
        var gate = new TestGate();
        try
        {
            Activity.Current = null;
            using var outer = source.StartActivity("chat outer");
            Assert.IsNotNull(outer);
            var call = new ReportedModelCall(null);
            call.Enter();
            try
            {
                // Same activity -> covered.
                Assert.IsTrue(ReportedModelCall.Covers(gate));

                // Child activity beneath outer -> covered.
                using (var child = source.StartActivity("route"))
                {
                    Assert.IsNotNull(child);
                    Assert.IsTrue(ReportedModelCall.Covers(gate));
                }

                // Tool invocation beneath outer -> not covered (a tool's own model call gets its own span).
                using (var tool = source.StartActivity("execute_tool get_forecast"))
                {
                    Assert.IsNotNull(tool);
                    Assert.IsFalse(ReportedModelCall.Covers(gate));
                }

                // Cleared Activity.Current -> detached trace, not covered.
                Activity.Current = null;
                Assert.IsFalse(ReportedModelCall.Covers(gate));

                // Fresh root trace started after clearing Activity.Current -> not covered.
                using (var unrelated = source.StartActivity("unrelated-root"))
                {
                    Assert.IsNotNull(unrelated);
                    Assert.IsFalse(ReportedModelCall.Covers(gate));
                }
            }
            finally
            {
                call.End();
            }
        }
        finally
        {
            Activity.Current = previous;
        }
    }

    [TestMethod]
    public void Covers_RespectsGateIdentity_End_AndNone()
    {
        var previous = Activity.Current;
        var gateA = new TestGate();
        var gateB = new TestGate();
        try
        {
            Activity.Current = null;
            var specific = new ReportedModelCall(gateA);
            specific.Enter();
            Assert.IsTrue(ReportedModelCall.Covers(gateA));
            Assert.IsFalse(ReportedModelCall.Covers(gateB));

            specific.End();
            Assert.IsFalse(ReportedModelCall.Covers(gateA));

            ReportedModelCall.None.Enter();
            Assert.IsFalse(ReportedModelCall.Covers(gateA));
        }
        finally
        {
            Activity.Current = previous;
        }
    }

    private static ActivityListener ListenTo(string sourceName)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = candidate => candidate.Name == sourceName,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private sealed class TestGate : IModelCallGate
    {
        public object Telemetry { get; } = new();
    }
}
