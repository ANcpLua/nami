using System.Collections.Immutable;
using Nami.Collector.Storage;

namespace Nami.UnitTests.Hosting;

/// <summary>
///     Each limit of a hosted project (docs/specs/hosted.md, "Limits") as the pure rule it is: a value goes in, a value comes
///     out, no store and no clock. What the store does with them is in Nami.IntegrationTests/HostedProjectsTests.
/// </summary>
[TestClass]
[TestCategory("Fast")]
public class HostedRulesTests(TestContext context)
{
    private const long CheckpointReserveBytes = 256L * 1024 * 1024;

    private static readonly HostedOptions s_options = new() { Mode = "on", ProjectRecords = 10 };
    private static readonly Moment s_now = At(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
    private static readonly CopyCount s_copy = CopyCount.Of(s_options, [], TimeSpan.Zero, s_now);

    private static Moment At(DateTimeOffset utc) => new(utc, utc - DateTimeOffset.UnixEpoch);

    private static Moment After(TimeSpan time) => At(s_now.Utc + time);

    private static ProjectCount Project(Func<ProjectRow, ProjectRow>? change = null)
    {
        var row = new ProjectRow
        {
            ProjectId = "p", ReadKeyHash = "r", IngestKeyHash = "s", CreatedUnixNano = s_now.UnixNano, LastUsedUnixNano = s_now.UnixNano, UsageMonth = s_now.Month,
            MonthRecords = 0, MonthBytes = 0, RefusedFromUnixNano = 0, RefusedUntilUnixNano = 0, RefusedReason = "", Deleting = 0
        };
        return ProjectCount.Of(change is null ? row : change(row), ["known"], s_now);
    }

    private static Charge? Write(ProjectCount? project, long records, Moment now, long bytes = 0, params string[] services) =>
        HostedRules.Write(s_options, s_copy, project, records, bytes, services, now);

    private static ProjectRow Charged(Charge? charge) =>
        charge is ProjectRow row ? row : throw new AssertFailedException("Not counted: " + (charge is Refusal refusal ? refusal.Message : "nothing"));

    private static Refusal Refused(Charge? charge) =>
        charge is Refusal refusal ? refusal : throw new AssertFailedException("Not refused.");

    [TestMethod]
    public void Month_IsFullAtItsLimit_AndOneMomentDecidesWhichMonthItIs()
    {
        var project = Project(static row => row with { MonthRecords = 9, MonthBytes = 99_999_999 });
        var last = At(new DateTimeOffset(2026, 12, 31, 23, 59, 59, TimeSpan.Zero).AddTicks(9_999_999));
        Assert.AreEqual(10, Charged(Write(project, 1, last)).MonthRecords);
        Assert.AreEqual("This project reached its limit for the month, 10 records or 100 MB. nami takes its telemetry again on 2027-01-01 (UTC).",
            Refused(Write(project, 2, last)).Message);
        Assert.IsNull(Refused(Write(project, 0, last, bytes: 2)).RetryAfterSeconds, "Sending it again this month does not help.");

        var next = Charged(Write(project, 2, At(last.Utc.AddTicks(1))));
        Assert.AreEqual((2L, 0L, s_now.Month + 1), (next.MonthRecords, next.MonthBytes, next.UsageMonth), "A tick later the month is new.");
    }

    [TestMethod]
    public void Export_IsRefusedForWhatHelpsLeast_BeforeItIsRead()
    {
        var spent = Project(static row => row with { MonthRecords = 10 });
        var busy = HostedRules.Worked(s_copy, TimeSpan.FromHours(2), s_now);
        Assert.IsNull(HostedRules.Export(s_options, s_copy, Project(), s_now));
        Assert.Contains("deleted", HostedRules.Export(s_options, s_copy with { IsFull = true }, Project(static row => row with { Deleting = 1 }), s_now)!.Value.Message);
        Assert.Contains("is full", HostedRules.Export(s_options, s_copy with { IsFull = true }, spent, s_now)!.Value.Message);
        Assert.Contains("again on 2027-01-01", HostedRules.Export(s_options, busy, spent, s_now)!.Value.Message);
        Assert.Contains("computing time", HostedRules.Export(s_options, busy, Project(), s_now)!.Value.Message);
        Assert.IsNull(HostedRules.Export(s_options, s_copy, spent, After(TimeSpan.FromDays(22))), "January has its own count.");
    }

    [TestMethod]
    public void Exports_CountOneEach_AndOneMoreForEach64KiB()
    {
        var project = Project();
        for (var sent = 0; sent < 599; sent++) project = HostedRules.Exported(project, 64 * 1024, s_now);
        Assert.IsNull(HostedRules.Export(s_options, s_copy, project, s_now), "1,198 of 1,200.");
        project = HostedRules.Exported(project, 5 * 64 * 1024, s_now);
        Assert.AreEqual(3, HostedRules.Export(s_options, s_copy, project, s_now)!.Value.RetryAfterSeconds, "Four units at two a second.");
        Assert.IsNull(HostedRules.Export(s_options, s_copy, project, After(TimeSpan.FromSeconds(3))));
    }

    [TestMethod]
    public void Services_AreCountedOnce_AndANameHas200Characters()
    {
        string[] most = [.. Enumerable.Range(0, HostedLimits.Services - 1).Select(static index => "s" + index)];
        Charged(Write(Project(), 1, s_now, services: ["known", .. most]));
        Assert.Contains("at most 50 services", Refused(Write(Project(), 1, s_now, services: ["one more", .. most])).Message);
        Charged(Write(Project(), 1, s_now, services: new string('s', 200)));
        Assert.Contains("at most 200 characters", Refused(Write(Project(), 1, s_now, services: new string('s', 201))).Message);
    }

    [TestMethod]
    public void Write_OfTheOperatorsOwnProject_IsRefusedOnlyByAFullStore()
    {
        Assert.IsNull(Write(null, 1_000, s_now));
        Assert.Contains("is full", Refused(HostedRules.Write(s_options, s_copy with { IsFull = true }, null, 1, 1, [], s_now)).Message);
    }

    [TestMethod]
    public void Gap_BeginsWithWhatIsLost_EndsWithTheNextWrite_AndGoesOnWithinADay()
    {
        var short_ = HostedRules.Refused(Project(), new Refusal("later", 60), s_now);
        Assert.AreEqual(0UL, short_.Row.RefusedFromUnixNano, "An exporter waits a minute: nothing is lost.");

        var open = HostedRules.Refused(Project(), new Refusal("spent", null), s_now);
        Assert.AreEqual((s_now.UnixNano, 0UL, "spent"), (open.Row.RefusedFromUnixNano, open.Row.RefusedUntilUnixNano, open.Row.RefusedReason));
        Assert.AreEqual(open, HostedRules.Refused(open, new Refusal("again", null), After(TimeSpan.FromHours(1))), "One gap, with its first reason.");

        var taken = After(TimeSpan.FromHours(2));
        var closed = HostedRules.Stored(open, Charged(Write(open, 1, taken)), []);
        Assert.AreEqual(taken.UnixNano, closed.Row.RefusedUntilUnixNano);
        var soon = HostedRules.Refused(closed, new Refusal("spent", null), After(TimeSpan.FromHours(25)));
        Assert.AreEqual((s_now.UnixNano, 0UL), (soon.Row.RefusedFromUnixNano, soon.Row.RefusedUntilUnixNano), "The same gap goes on.");
        var late = After(TimeSpan.FromHours(26));
        Assert.AreEqual(late.UnixNano, HostedRules.Refused(closed, new Refusal("spent", null), late).Row.RefusedFromUnixNano, "A day later it is another one.");
    }

    [TestMethod]
    public void Stored_LeavesARefusalThatArrivedMeanwhile_AndTheLaterUse()
    {
        var charged = Charged(Write(Project(), 3, s_now, services: "new"));
        var later = After(TimeSpan.FromSeconds(1));
        var meanwhile = HostedRules.Used(HostedRules.Refused(Project(), new Refusal("spent", null), later), later);
        var stored = HostedRules.Stored(meanwhile, charged, ["new"]);
        Assert.AreEqual((3L, later.UnixNano, 0UL), (stored.Row.MonthRecords, stored.Row.RefusedFromUnixNano, stored.Row.RefusedUntilUnixNano));
        Assert.AreEqual(later.UnixNano, stored.Row.LastUsedUnixNano);
        Assert.IsTrue(stored.Services.SetEquals(["known", "new"]));
    }

    [TestMethod]
    public void Creation_HasADailyNumber_ATotal_AndSaysWhenItGoesOn()
    {
        var options = new HostedOptions { Mode = "on", ProjectsPerDay = 2, Projects = 3 };
        var copy = CopyCount.Of(options, [s_now.UnixNano], TimeSpan.Zero, s_now);
        var hour = After(TimeSpan.FromHours(1));
        (copy, var refusal) = HostedRules.Create(options, copy, 1, hour);
        Assert.IsNull(refusal);
        (var same, refusal) = HostedRules.Create(options, copy, 1, hour);
        Assert.AreEqual("This nami has made as many projects as it does in a day. Try again in 23 hours.", refusal!.Value.Message);
        Assert.AreSequenceEqual(copy.Created, same.Created, "A refused one is not counted.");
        (copy, refusal) = HostedRules.Create(options, copy, 1, After(TimeSpan.FromDays(1)));
        Assert.IsNull(refusal, "The first one is a day old.");
        Assert.HasCount(2, copy.Created);
        Assert.Contains("holds as many projects as it takes", HostedRules.Create(options, copy, 3, After(TimeSpan.FromDays(9))).Refusal!.Value.Message);
        Assert.Contains("full and takes no new projects", HostedRules.Create(options, copy with { IsFull = true }, 0, After(TimeSpan.FromDays(9))).Refusal!.Value.Message);
    }

    [TestMethod]
    public void Call_WaitsForTheProjectsUnits_AndForTheAnswersOfTheWholeCopy()
    {
        // 0.2 for the call, 9 for the time, 4 for each megabyte sent, and each answer is sent twice.
        var asked = HostedRules.Called(Project(), TimeSpan.FromSeconds(9), HostedRules.AnswerMegabytes(500_000), s_now);
        Assert.AreEqual(200 - 13.2, asked.Calls.Left, 1e-9);
        var spent = asked with { Calls = asked.Calls.Take(187, s_now) };
        Assert.AreEqual("This project has asked as much as nami answers for one project in this time. Try again in 13 seconds.",
            HostedRules.Call(s_copy, spent, s_now)!.Value.Message, "0.2 units at sixty an hour.");
        Assert.IsNull(HostedRules.Call(s_copy, spent, After(TimeSpan.FromSeconds(13))));
        var answered = s_copy with { Answers = s_copy.Answers.Take(501, s_now) };
        Assert.Contains("answered as much as it does in a day", HostedRules.Call(answered, Project(), s_now)!.Value.Message);
    }

    [TestMethod]
    public void ProcessorTime_CountsWhatWasUsedSinceTheLastMeasure_AndTheLaterOfTwoThatCross()
    {
        var copy = CopyCount.Of(new HostedOptions { CpuPercent = 10 }, [], TimeSpan.FromHours(5), s_now);
        copy = HostedRules.Worked(copy, TimeSpan.FromHours(5) + TimeSpan.FromSeconds(390), s_now);
        Assert.AreEqual(copy, HostedRules.Worked(copy, TimeSpan.FromHours(5) + TimeSpan.FromSeconds(100), s_now));
        Assert.AreEqual(301, HostedRules.Call(copy, Project(), s_now)!.Value.RetryAfterSeconds, "Thirty seconds at 360 an hour.");
    }

    [TestMethod]
    [DataRow(30, false, 7, -1, false, ArgumentsDisplayName = "Unused, one second before 7 days")]
    [DataRow(30, false, 7, 0, true, ArgumentsDisplayName = "Unused, at 7 days")]
    [DataRow(3, false, 3, 0, true, ArgumentsDisplayName = "Unused, shorter IdleDays applies")]
    [DataRow(30, true, 30, -1, false, ArgumentsDisplayName = "Used, one second before IdleDays")]
    [DataRow(30, true, 30, 0, true, ArgumentsDisplayName = "Used, at IdleDays")]
    public void Project_ExpiresUnused(int idleDays, bool wasUsed, int elapsedDays, int offsetSeconds, bool expired)
    {
        var lastUsed = wasUsed ? After(TimeSpan.FromSeconds(1)) : s_now;
        var project = wasUsed ? HostedRules.Used(Project(), lastUsed) : Project();
        var now = At(lastUsed.Utc + TimeSpan.FromDays(elapsedDays) + TimeSpan.FromSeconds(offsetSeconds));
        Assert.AreEqual(expired, HostedRules.IsExpired(new HostedOptions { IdleDays = idleDays }, project.Row, now));
    }

    [TestMethod]
    public void Project_BeingDeleted_IsExpiredImmediately() =>
        Assert.IsTrue(HostedRules.IsExpired(new HostedOptions(), Project(static row => row with { Deleting = 1 }).Row, s_now));

    [TestMethod]
    [DataRow(2_999_999L, CheckpointReserveBytes, false, ArgumentsDisplayName = "One byte below the ceiling, at reserve")]
    [DataRow(3_000_000L, CheckpointReserveBytes, true, ArgumentsDisplayName = "The ceiling")]
    [DataRow(0L, CheckpointReserveBytes - 1, true, ArgumentsDisplayName = "DuckDB needs room on the volume for its checkpoints")]
    public void Store_IsFullAtItsCeiling_OrWithTooLittleLeftOnItsVolume(long usedBytes, long freeBytes, bool full) =>
        Assert.AreEqual(full, HostedRules.IsFull(new HostedOptions { StoreMegabytes = 3 }, usedBytes, freeBytes));

    [TestMethod]
    public void Allowance_IsUsedUp_GrowsBack_AndDoesNotCareHowOftenItIsAsked()
    {
        var allowance = Allowance.Full(100, 60, s_now).Take(99, s_now);
        Assert.AreEqual(0, allowance.SecondsToWait(s_now));
        allowance = allowance.Take(31, s_now);
        Assert.AreEqual(1801, allowance.SecondsToWait(s_now), "Thirty units at sixty an hour.");
        var often = allowance;
        for (var minute = 1; minute <= 31; minute++) often = often.Take(0, After(TimeSpan.FromMinutes(minute)));
        Assert.AreEqual(1, often.Left, 1e-9);
        Assert.AreEqual(0, allowance.SecondsToWait(After(TimeSpan.FromMinutes(31))));
        Assert.IsGreaterThan(0, allowance.Take(101, After(TimeSpan.FromDays(10))).SecondsToWait(After(TimeSpan.FromDays(10))), "Nobody saves up more than the most.");
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task Turns_AreTakenInOrder_AndACallerThatLeftIsPassedOver()
    {
        var turns = new Turns(3);
        Assert.IsTrue(await turns.EnterAsync(context.CancellationToken));
        using var leaves = new CancellationTokenSource();
        var second = turns.EnterAsync(leaves.Token);
        var third = turns.EnterAsync(context.CancellationToken);
        Assert.IsFalse(await turns.EnterAsync(context.CancellationToken), "A fourth is told at once.");
        Assert.IsFalse(second.IsCompleted);
        await leaves.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => second);
        turns.Leave();
        Assert.IsTrue(await third);
        turns.Leave();
        Assert.IsTrue(await turns.EnterAsync(context.CancellationToken));
    }
}
