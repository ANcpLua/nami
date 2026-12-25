using System.Text.Json;
using Nami.Tests.Infrastructure;

namespace Nami.IntegrationTests;

/// <summary>
///     What the sign-in does that the published host cannot show from outside: when time passes (docs/specs/sign-in.md,
///     "How long things last"), whom it counts wrong keys against, what becomes of Claude's document while claude.ai is
///     out of order, and what a reader of the store can forge. A Bun fixture runs nami's own classes.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class SignInClockTests(TestContext context)
{
    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task SignIn_WhatCannotBeSeenFromOutside_HoldsToo()
    {
        var directory = context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory.");
        var result = await ProcessRunner.RunAsync("bun",
            [Path.Combine(ProcessRunner.RepositoryRoot, "tests/Nami.IntegrationTests/Fixtures/sign-in-clock.ts"), directory],
            ProcessRunner.RepositoryRoot, context.CancellationToken);
        Assert.AreEqual(0, result.ExitCode, result.Output + result.Error);
        using var document = JsonDocument.Parse(result.Output);
        var seen = document.RootElement;

        foreach (var (name, expected) in ((string, bool)[])[
                     ("missingRedirectUriRejected", true), ("missingRedirectUriConsumedCode", true),
                     ("codeInTime", true), ("codeTooLate", false),
                     ("earlierAccessWithinItsHour", true), ("earlierAccessAfterItsHour", false),
                     ("accessWithinItsHour", true), ("accessAfterItsHour", false),
                     ("repeatWithinAMinuteIsTheSameAnswer", true), ("repeatAfterARestartIsTheSameAnswer", true),
                     ("repeatAfterAMinute", false), ("keptAfterThatReplay", false),
                     ("usedForMonths", true), ("idleForThirtyDays", false)])
            Assert.AreEqual(expected, seen.GetProperty(name).GetBoolean(), name);
        Assert.AreEqual(3570, seen.GetProperty("repeatCountsDown").GetInt32(), "A repeated answer says how long the token still lasts.");
        Assert.Contains("A refresh token came back after its use", Assert.ContainsSingle(seen.GetProperty("reports").EnumerateArray()).GetString()!);

        Assert.AreEqual(900, seen.GetProperty("waitAtOnce").GetInt32());
        Assert.AreEqual(0, seen.GetProperty("waitOfAnother").GetInt32());
        Assert.AreEqual(0, seen.GetProperty("waitAfterTheWindow").GetInt32());

        Assert.AreEqual(1, seen.GetProperty("addressesKept").GetInt32(), "An address is forgotten when its window is over.");

        Assert.IsFalse(seen.GetProperty("oldestOfTwentyOne").GetBoolean(), "A hosted project has at most twenty sign-ins.");
        Assert.IsTrue(seen.GetProperty("secondOfTwentyOne").GetBoolean());
        Assert.IsTrue(seen.GetProperty("keyOfAStranger").GetBoolean());
        Assert.AreEqual(0, seen.GetProperty("afterTheProjectIsGone").GetInt32());
        Assert.IsTrue(seen.GetProperty("codeAtTheLimit").GetBoolean(), "The next consent does not take a code that is about to be redeemed.");
        Assert.AreSequenceEqual([false, true], seen.GetProperty("atTheLimit").EnumerateArray().Select(static works => works.GetBoolean()), "The least recently used goes.");

        var callers = seen.GetProperty("callers");
        foreach (var (name, expected) in ((string, string)[])[
                     ("direct", "203.0.113.7"), ("directThatClaimsAnother", "203.0.113.7"),
                     ("directThatClaimsAnotherOnRailway", "203.0.113.7"), ("throughAProxyThatPassesRealIpOn", "198.51.100.1"),
                     ("throughRailway", "198.51.100.1"), ("throughRailwayMapped", "198.51.100.1"),
                     ("directThatClaimsAnotherOnFly", "203.0.113.7"), ("throughFly", "198.51.100.1"), ("throughAProxyThatPassesFlyClientIpOn", "198.51.100.1"),
                     ("throughAProxyThatAppends", "198.51.100.1"), ("throughAProxyThatSaysNonsense", "127.0.0.1"),
                     ("throughAProxyThatWritesHex", "198.51.100.1"),
                     ("overIpv6", "2001:db8:0:0"), ("overIpv6Neighbour", "2001:db8:0:0"), ("overIpv6Elsewhere", "2001:db8:0:1"),
                     ("nonCanonicalMappedA", "192.0.2.1"), ("nonCanonicalMappedB", "192.99.99.99"),
                     ("compressedMappedA", "1.2.3.4"), ("compressedMappedB", "1.9.9.9"),
                     ("ipv4Compatible", "0:0:0:0"), ("embeddedIpv4", "2001:db8:0:0"),
                     ("unknown", "")])
            Assert.AreEqual(expected, callers.GetProperty(name).GetString(), name);
        var platforms = seen.GetProperty("platforms");
        foreach (var (name, expected) in ((string, string)[])[("railway", "railway europe-west4-drams3a"), ("fly", "fly fra"), ("aMacThatUsesFly", "nowhere")])
            Assert.AreEqual(expected, platforms.GetProperty(name).GetString(), name);

        Assert.AreEqual("Claude Code", seen.GetProperty("document").GetString());
        Assert.AreEqual(1, seen.GetProperty("askedWhileFresh").GetInt32());
        Assert.AreEqual("Claude Code", seen.GetProperty("documentWhileOutOfOrder").GetString(), "The last good document serves for a day.");
        Assert.AreEqual(11, seen.GetProperty("askedWhileOutOfOrder").GetInt32(), "A hundred strangers cause ten requests a minute at most.");
        Assert.AreEqual(JsonValueKind.Null, seen.GetProperty("documentAfterADayOutOfOrder").ValueKind);
        Assert.AreEqual("Claude Code", seen.GetProperty("documentAfterwards").GetString());
        Assert.AreEqual("http://localhost/callback", Assert.ContainsSingle(seen.GetProperty("forgedClientMaySendTo").EnumerateArray()).GetString());
        Assert.IsTrue(seen.GetProperty("longProtoRefusalValid").GetBoolean(), "Protobuf varint encoding must handle messages >= 16384 bytes.");
        Assert.AreEqual(200, seen.GetProperty("intakeEvictionFastStatus").GetInt32());
        Assert.IsGreaterThanOrEqualTo(1, seen.GetProperty("intakeEvictionEvictedCount").GetInt32());
        Assert.IsTrue(seen.GetProperty("intakeMaxHeldWithinLimit").GetBoolean(), "Evicted slow readers must release held bytes synchronously so held never exceeds 32 MiB.");
        Assert.AreEqual(0, seen.GetProperty("intakeHeldAfterCleanup").GetInt32());
        Assert.AreEqual(8, seen.GetProperty("projectsMaxLookupsEngineCalls").GetInt32());
        Assert.IsTrue(seen.GetProperty("projectsCoalescedSamePromise").GetBoolean());
        Assert.AreSequenceEqual(["collector_unavailable", "collector_unavailable"],
            seen.GetProperty("projectsExcessRejectedCodes").EnumerateArray().Select(static code => code.GetString()!));
        Assert.IsTrue(seen.GetProperty("projectsAcceptedAfterSlotFreed").GetBoolean());
    }
}
