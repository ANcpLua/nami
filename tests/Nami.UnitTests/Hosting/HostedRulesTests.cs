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

    // A copy that has been running since 1970 without a break, so that its own days are those of the calendar.
    private static Moment At(DateTimeOffset utc) => new(utc, utc - DateTimeOffset.UnixEpoch);

    private static Moment After(TimeSpan time) => At(s_now.Utc + time);

    private static ProjectCount Project(Func<ProjectRow, ProjectRow>? change = null)
    {
        var row = new ProjectRow
        {
            ProjectId = "p", ReadKeyHash = "r", IngestKeyHash = "s", CreatedUnixNano = s_now.UnixNano, CreatedRunningNano = s_now.RunningNano, LastAskedDay = 0, LastSentDay = 0, UsageMonth = s_now.Month,
            MonthRecords = 0, MonthBytes = 0, Deleting = 0
        };
        return ProjectCount.Of(change is null ? row : change(row), ["known"], [], s_now);
    }

    private static Charge? Write(ProjectCount? project, long records, Moment now, long bytes = 0, params string[] services) =>
        HostedRules.Write(s_options, s_copy, project, records, bytes, services, now);

    private static Charged Taken(Charge? charge) =>
        charge is Charged charged ? charged : throw new AssertFailedException("Not counted: " + (charge is Refusal refusal ? refusal.Message : "nothing"));

    private static Refusal Refused(Charge? charge) =>
        charge is Refusal refusal ? refusal : throw new AssertFailedException("Not refused.");

    [TestMethod]
    public void Month_IsFullAtItsLimit_AndOneMomentDecidesWhichMonthItIs()
    {
        var project = Project(static row => row with { MonthRecords = 9, MonthBytes = 99_999_999 });
        var last = At(new DateTimeOffset(2026, 12, 31, 23, 59, 59, TimeSpan.Zero).AddTicks(9_999_999));
        var most = Taken(Write(project, 1, last, bytes: 1)).Row;
        Assert.AreEqual((10L, 100_000_000L), (most.MonthRecords, most.MonthBytes), "The last record and the last byte are the project's.");
        Assert.AreEqual("This project reached its limit for the month, 10 records or 100 MB. nami takes its telemetry again on 2027-01-01 (UTC).",
            Refused(Write(project, 2, last)).Message);
        Assert.IsNull(Refused(Write(project, 0, last, bytes: 2)).RetryAfterSeconds, "Sending it again this month does not help.");

        var next = Taken(Write(project, 2, At(last.Utc.AddTicks(1)))).Row;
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
        var refusal = HostedRules.Export(s_options, s_copy, project, s_now)!.Value;
        Assert.AreEqual(3, refusal.RetryAfterSeconds, "Four units at two a second.");
        Assert.StartsWith("This project sends more exports than nami takes from one project. ", refusal.Message);
        Assert.IsNull(HostedRules.Export(s_options, s_copy, project, After(TimeSpan.FromSeconds(3))));
    }

    [TestMethod]
    public void Services_AreCountedOnce_AndANameHas200Characters()
    {
        string[] most = [.. Enumerable.Range(0, HostedLimits.Services - 1).Select(static index => "s" + index)];
        Taken(Write(Project(), 1, s_now, services: ["known", .. most]));
        Assert.Contains("at most 50 services", Refused(Write(Project(), 1, s_now, services: ["one more", .. most])).Message);
        Taken(Write(Project(), 1, s_now, services: new string('s', 200)));
        Assert.Contains("at most 200 characters", Refused(Write(Project(), 1, s_now, services: new string('s', 201))).Message);
    }

    [TestMethod]
    public void Stream_IsOneRecordAMonth_AndLaterCountsOnlyByWhatItGrows()
    {
        var month = s_now.MonthUnixNano;
        var held = new StreamSize(month + 10, 100, 20);
        Assert.AreEqual(new StreamCharge(true, 1, 120), HostedRules.Stream(null, held, s_now), "A new stream counts whole.");
        Assert.AreEqual(new StreamCharge(true, 0, 0), HostedRules.Stream(held, new StreamSize(month + 11, 90, 19), s_now), "The next value takes its place and costs nothing.");
        Assert.AreEqual(new StreamCharge(true, 0, 7), HostedRules.Stream(held, new StreamSize(month + 11, 105, 22), s_now), "What grows counts, the row and the value each for itself.");
        Assert.AreEqual(new StreamCharge(true, 0, 5), HostedRules.Stream(held, new StreamSize(month + 11, 105, 1), s_now), "A shorter value pays for no longer row: nami keeps the longest description.");
        Assert.AreEqual(new StreamCharge(false, 0, 0), HostedRules.Stream(held, held with { ValueBytes = 9_000 }, s_now), "A second value of the same time is not stored.");
        Assert.AreEqual(new StreamCharge(false, 0, 5), HostedRules.Stream(held, new StreamSize(month + 9, 105, 9_000), s_now), "Neither is one that comes late, but its row is.");

        Assert.AreEqual(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero) - DateTimeOffset.UnixEpoch, TimeSpan.FromTicks((long)(month / 100)));
        Assert.AreEqual(new StreamCharge(true, 0, 0), HostedRules.Stream(held with { TimeUnixNano = month }, held, s_now));
        Assert.AreEqual(new StreamCharge(true, 1, 120), HostedRules.Stream(held with { TimeUnixNano = month - 1 }, held, s_now), "What nami holds is from last month: the stream counts again.");
    }

    [TestMethod]
    public void Write_OfTheOperatorsOwnProject_IsRefusedOnlyByAFullStore()
    {
        Assert.IsNull(Write(null, 1_000, s_now));
        Assert.Contains("is full", Refused(HostedRules.Write(s_options, s_copy with { IsFull = true }, null, 1, 1, [], s_now)).Message);
    }

    private static readonly Refusal s_spent = new("spent", null), s_storeFull = new("full", null);

    private static ProjectCount Take(ProjectCount project, Moment now) => HostedRules.Stored(project, Taken(Write(project, 1, now)), []);

    private static void AssertGaps(ProjectCount project, params (Moment From, Moment? Until, string Reason)[] gaps) =>
        Assert.AreSequenceEqual(gaps.Select(static gap => (gap.From.UnixNano, gap.Until?.UnixNano ?? 0, gap.Reason)).ToArray(),
            project.Gaps.Select(static gap => (gap.FromUnixNano, gap.UntilUnixNano, gap.Reason)).ToArray());

    [TestMethod]
    public void Gap_BeginsWithWhatIsLost_EndsWithTheNextWrite_AndGoesOnWithinADay()
    {
        AssertGaps(HostedRules.Refused(Project(), new Refusal("later", 60), s_now)); // An exporter waits a minute: nothing is lost.

        var open = HostedRules.Refused(Project(), s_spent, s_now);
        AssertGaps(open, (s_now, null, "spent"));
        Assert.AreSame(open, HostedRules.Refused(open, s_spent, s_now), "Two refusals at the same moment make one gap.");
        Assert.AreSame(open, HostedRules.Refused(open, s_spent, After(TimeSpan.FromHours(1))), "One gap, and nothing to store.");

        var taken = After(TimeSpan.FromHours(2));
        var closed = Take(open, taken);
        AssertGaps(closed, (s_now, taken, "spent"));
        Assert.IsEmpty(Taken(Write(closed, 1, After(TimeSpan.FromHours(3)))).Closed, "A gap ends once.");
        AssertGaps(HostedRules.Refused(closed, s_spent, After(TimeSpan.FromHours(25))), (s_now, null, "spent"));
        var late = After(TimeSpan.FromHours(26));
        AssertGaps(HostedRules.Refused(closed, s_spent, late), (s_now, taken, "spent"), (late, null, "spent"));
    }

    [TestMethod]
    public void Gap_NamesTheLimitThatRefused_AndNoOther()
    {
        var (hour, taken, again) = (After(TimeSpan.FromHours(1)), After(TimeSpan.FromHours(2)), After(TimeSpan.FromHours(3)));
        var both = HostedRules.Refused(HostedRules.Refused(Project(), s_spent, s_now), s_storeFull, hour);
        AssertGaps(both, (s_now, null, "spent"), (hour, null, "full"));
        both = Take(both, taken);
        AssertGaps(both, (s_now, taken, "spent"), (hour, taken, "full"));
        AssertGaps(HostedRules.Refused(both, s_spent, again), (s_now, null, "spent"), (hour, taken, "full"));

        // The wait of a refusal is over when somebody reads of it, and differs each time while the limit is the same.
        var busy = HostedRules.Worked(s_copy, TimeSpan.FromHours(2), s_now);
        var refusal = HostedRules.Export(s_options, busy, Project(), s_now)!.Value;
        Assert.Contains("Try again in", refusal.Message);
        AssertGaps(HostedRules.Refused(Project(), refusal, s_now), (s_now, null, "This nami has used the computing time it has for now."));
    }

    [TestMethod]
    public void Gap_AfterTheClockWasSetBack_BeginsNow_WhereAnAnswerShowsIt()
    {
        var (ahead, aheadTaken, now) = (After(TimeSpan.FromHours(2)), After(TimeSpan.FromHours(3)), After(TimeSpan.FromMinutes(10)));
        var closed = Take(HostedRules.Refused(Project(), s_spent, ahead), aheadTaken);
        AssertGaps(HostedRules.Refused(closed, s_spent, now), (now, null, "spent"), (ahead, aheadTaken, "spent"));
        var open = HostedRules.Refused(HostedRules.Refused(Project(), s_spent, ahead), s_spent, now);
        AssertGaps(open, (now, null, "spent"), (ahead, null, "spent"));
        AssertGaps(Take(open, After(TimeSpan.FromMinutes(20))), (now, After(TimeSpan.FromMinutes(20)), "spent"), (ahead, ahead, "spent"));
    }

    [TestMethod]
    public void Gap_IsForgotten_WhenNoTelemetryOfItsTimeIsKept()
    {
        var (end, late) = (After(TimeSpan.FromHours(2)), After(TimeSpan.FromHours(26)));
        var both = HostedRules.Refused(Take(HostedRules.Refused(Project(), s_spent, s_now), end), s_storeFull, late);
        Assert.HasCount(2, HostedRules.Forgotten(both, end.UnixNano).Gaps, "Telemetry of its last moment is still there.");
        AssertGaps(HostedRules.Forgotten(both, end.UnixNano + 1), (late, null, "full"));
        AssertGaps(HostedRules.Forgotten(both, ulong.MaxValue), (late, null, "full")); // One that is open is not over.
    }

    [TestMethod]
    public void Stored_LeavesARefusalAndAQuestionThatArrivedMeanwhile()
    {
        var charged = Taken(Write(Project(), 3, s_now, services: "new"));
        var later = After(TimeSpan.FromSeconds(1));
        var meanwhile = HostedRules.Used(HostedRules.Refused(Project(), new Refusal("spent", null), later), asks: true, After(TimeSpan.FromDays(1)))!;
        var stored = HostedRules.Stored(meanwhile, charged, ["new"]);
        Assert.AreEqual((3L, later.UnixNano, 0UL), (stored.Row.MonthRecords, Assert.ContainsSingle(stored.Gaps).FromUnixNano, stored.Gaps[0].UntilUnixNano));
        Assert.AreEqual((s_now.Day + 1, s_now.Day), (stored.Row.LastAskedDay, stored.Row.LastSentDay));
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
    [DataRow(0, 119, "119 seconds", ArgumentsDisplayName = "119 seconds before the day is over")]
    [DataRow(1, 120, "2 minutes", ArgumentsDisplayName = "A tick earlier")]
    public void Creation_WorksAgain_AfterTheWaitItNamed(int ticksEarlier, int seconds, string words)
    {
        var options = new HostedOptions { Mode = "on", ProjectsPerDay = 1 };
        var copy = CopyCount.Of(options, [s_now.UnixNano], TimeSpan.Zero, s_now);
        var asked = After(TimeSpan.FromDays(1) - TimeSpan.FromSeconds(119) - TimeSpan.FromTicks(ticksEarlier));
        var refusal = HostedRules.Create(options, copy, 1, asked).Refusal!.Value;
        Assert.AreEqual(seconds, refusal.RetryAfterSeconds);
        Assert.EndsWith(" Try again in " + words + ".", refusal.Message);
        Assert.IsNull(HostedRules.Create(options, copy, 1, At(asked.Utc.AddSeconds(seconds))).Refusal, "Whoever waits as long as it says has waited long enough.");
    }

    [TestMethod]
    public void Call_WaitsForTheProjectsUnits_AndForTheAnswersOfTheWholeCopy()
    {
        // 0.2 for the call, 9 for the time, 4 for each megabyte sent, and each answer is sent twice.
        var asked = HostedRules.Called(Project(), TimeSpan.FromSeconds(9), HostedRules.AnswerMegabytes(500_000), s_now);
        Assert.AreEqual(200 - 13.2, asked.Calls.Left, 1e-9);
        var spent = asked with { Calls = asked.Calls.Take(187, s_now) };
        Assert.StartsWith("This project has asked as much as nami answers for one project in this time. ", RefusedCall(s_copy, spent, s_now).Refusal.Message);
        var answered = s_copy with { Answers = s_copy.Answers.Take(501, s_now) };
        Assert.StartsWith("This nami has answered as much as it does in a day. ", RefusedCall(answered, Project(), s_now).Refusal.Message);
    }

    /// <summary>A call that is refused: the project after it and the refusal.</summary>
    private static (ProjectCount Project, Refusal Refusal) RefusedCall(CopyCount copy, ProjectCount project, Moment now) =>
        HostedRules.Call(copy, project, now) is ({ } rests, { } refusal) ? (rests, refusal) : throw new AssertFailedException("Not refused.");

    private static ProjectCount Sample() => Project(static row => row with { ProjectId = ProjectCount.SampleIdPrefix + "1" });

    [TestMethod]
    public void Call_AfterAnAllowanceIsUsedUp_IsRefusedUntilThereIsEnoughForAFewQuestions()
    {
        // 0.2 units at sixty an hour are back after 13 seconds, which is one call; ten minutes more bring fifty.
        var spent = Project() with { Calls = new Allowance(HostedLimits.CallUnits, HostedLimits.CallUnitsAnHour, -0.2, s_now.Running) };
        var (project, refusal) = RefusedCall(s_copy, spent, s_now);
        Assert.EndsWith(" nami answers this project again in 11 minutes and refuses every call until then.", refusal.Message);
        Assert.IsNull(refusal.RetryAfterSeconds, "A model that reads that it may retry does so at once.");

        var late = HostedRules.Called(project, TimeSpan.FromSeconds(9.8), 0, s_now);
        Assert.Contains("again in 21 minutes", RefusedCall(s_copy, late, s_now).Refusal.Message, "A call that was let in before is over now and took ten units.");

        (project, refusal) = RefusedCall(s_copy, project, After(TimeSpan.FromSeconds(30)));
        Assert.Contains("again in 10 minutes", refusal.Message, "Something is left again, and the project still rests: the end stays where it was.");
        (project, refusal) = RefusedCall(s_copy, project, After(TimeSpan.FromSeconds(612)));
        Assert.Contains("again in 2 minutes", refusal.Message, "Never in seconds.");

        var over = After(TimeSpan.FromSeconds(613));
        var calls = 0;
        for (; HostedRules.Call(s_copy, project, over).Refusal is null; calls++) project = HostedRules.Called(project, TimeSpan.Zero, 0, over);
        Assert.AreEqual(51, calls, "A question of Claude's takes 2 to 15.");
    }

    [TestMethod]
    public void Call_WhileAlreadyResting_DoesNotSlideRestUntilForwardOnRejectedCalls()
    {
        var spent = Project() with { Calls = new Allowance(HostedLimits.CallUnits, HostedLimits.CallUnitsAnHour, -10.0, s_now.Running) };
        var (resting, _) = RefusedCall(s_copy, spent, s_now);
        var originalUntil = resting.Rest!.Until;

        // Repeated rejected calls at fractional seconds and even while CPU is also tight must not slide Rest.Until forward.
        var busyCopy = HostedRules.Worked(s_copy, TimeSpan.FromHours(2), After(TimeSpan.FromMilliseconds(900)));
        foreach (var offset in new[] { TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(900), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30.9), TimeSpan.FromMinutes(5) })
        {
            var (after, _) = RefusedCall(busyCopy, resting, After(offset));
            Assert.AreEqual(originalUntil, after.Rest!.Until, $"Rejected call at +{offset} must not extend Rest.Until.");
            resting = after;
        }
    }

    private sealed class SteppingClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _utc = start;
        public void Advance(TimeSpan delta) => _utc += delta;
        public override DateTimeOffset GetUtcNow() => _utc;
        public override long GetTimestamp() => _utc.Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    [TestMethod]
    public void DeletedTombstones_ExpireAfterTtl_AndStayBounded()
    {
        var clock = new SteppingClock(s_now.Utc);
        var projects = new HostedProjects(s_options, [], clock);

        HostedProject Make(string id) => new(ProjectCount.Of(new ProjectRow
        {
            ProjectId = id, ReadKeyHash = "r_" + id, IngestKeyHash = "s_" + id,
            CreatedUnixNano = projects.Now.UnixNano, CreatedRunningNano = projects.Now.RunningNano,
            LastAskedDay = 0, LastSentDay = 0, UsageMonth = projects.Now.Month,
            MonthRecords = 0, MonthBytes = 0, Deleting = 0
        }, [], [], projects.Now));

        var first = Make("p_first");
        projects.Add(first);
        projects.Remove(first);
        Assert.AreEqual(1, projects.DeletedCount);
        Assert.ThrowsExactly<ProjectLimitException>(() => projects.Charge("p_first", 1, 10, ["app"]));

        // After 1 hour, tombstones are pruned.
        clock.Advance(TimeSpan.FromHours(1));
        projects.PruneDeleted();
        Assert.AreEqual(0, projects.DeletedCount);

        // Rapid deletions within the TTL stay capped at MaxDeleted (4096).
        for (var i = 0; i < 4200; i++)
        {
            var p = Make($"p_burst_{i}");
            projects.Add(p);
            projects.Remove(p);
        }

        Assert.IsLessThanOrEqualTo(4096, projects.DeletedCount, "Deleted tombstone dictionary must remain bounded.");
    }

    [TestMethod]
    public void Call_ToTheSample_IsAnsweredWhileHalfOfTheCopyIsLeft_AndTheRestIsForTheProjects()
    {
        // Three hundred visitors with their 24 calls each, five times what one person's project may ask at once.
        var sample = Sample();
        for (var calls = 0; calls < 300 * 24; calls++) sample = HostedRules.Called(sample, TimeSpan.FromMilliseconds(5), 0.01, s_now);
        Assert.IsNull(HostedRules.Call(s_copy, sample, s_now).Refusal, "Everybody shares it, so it has no allowance of its own.");

        // 500 MB of answers in a day and 540 seconds of a processor, saved up for an hour.
        foreach (var (enough, half, minutes) in ((CopyCount, CopyCount, int)[])
                 [
                     (s_copy with { Answers = s_copy.Answers.Take(249, s_now) }, s_copy with { Answers = s_copy.Answers.Take(250, s_now) }, 11),
                     (HostedRules.Worked(s_copy, TimeSpan.FromSeconds(269), s_now), HostedRules.Worked(s_copy, TimeSpan.FromSeconds(300), s_now), 14)
                 ])
        {
            Assert.IsNull(HostedRules.Call(enough, sample, s_now).Refusal);
            Assert.AreEqual($"Everybody who tries nami shares the sample project, and nami has answered as much for it as it can for now. nami answers this project again in {minutes} minutes and refuses every call until then.",
                RefusedCall(half, sample, s_now).Refusal.Message);
            Assert.IsNull(HostedRules.Call(half, Project(), s_now).Refusal, "The projects have the other half.");
            Assert.IsNull(HostedRules.Call(half, RefusedCall(half, sample, s_now).Project, After(TimeSpan.FromMinutes(minutes))).Refusal, "Whoever comes back when it says is answered.");
        }

        // A second of the processor is missing and 50 MB of answers, which take 2.4 hours to come back.
        var both = HostedRules.Worked(s_copy with { Answers = s_copy.Answers.Take(300, s_now) }, TimeSpan.FromSeconds(271), s_now);
        Assert.Contains("again in 3 hours", RefusedCall(both, sample, s_now).Refusal.Message, "Of two that are used up, the one that takes longer.");
    }

    [TestMethod]
    public void ProcessorTime_CountsWhatWasUsedSinceTheLastMeasure_AndTheLaterOfTwoThatCross()
    {
        var copy = CopyCount.Of(new HostedOptions { CpuPercent = 10 }, [], TimeSpan.FromHours(5), s_now);
        copy = HostedRules.Worked(copy, TimeSpan.FromHours(5) + TimeSpan.FromSeconds(390), s_now);
        Assert.AreEqual(copy, HostedRules.Worked(copy, TimeSpan.FromHours(5) + TimeSpan.FromSeconds(100), s_now));
        Assert.AreEqual(301, HostedRules.Export(s_options, copy, Project(), s_now)!.Value.RetryAfterSeconds, "Thirty seconds at 360 an hour.");
        Assert.AreEqual("This nami has used the computing time it has for now. nami answers this project again in 16 minutes and refuses every call until then.",
            RefusedCall(copy, Project(), s_now).Refusal.Message, "An exporter sends again when something is left; a question needs more.");
    }

    [TestMethod]
    [DataRow(30, false, 7, -1, false, ArgumentsDisplayName = "Unused, one second before 7 days")]
    [DataRow(30, false, 7, 0, true, ArgumentsDisplayName = "Unused, at 7 days")]
    [DataRow(3, false, 3, -1, false, ArgumentsDisplayName = "Unused, one second before a shorter IdleDays")]
    [DataRow(3, false, 3, 0, true, ArgumentsDisplayName = "Unused, shorter IdleDays applies")]
    [DataRow(30, true, 30, -1, false, ArgumentsDisplayName = "Used, one second before IdleDays")]
    [DataRow(30, true, 30, 0, true, ArgumentsDisplayName = "Used, at IdleDays")]
    public void Project_ExpiresUnused(int idleDays, bool wasUsed, int elapsedDays, int offsetSeconds, bool expired)
    {
        var project = wasUsed ? HostedRules.Used(Project(), asks: true, After(TimeSpan.FromSeconds(1)))! : Project();
        // From the creation, or from the end of the day on which it was used.
        var from = wasUsed ? After(TimeSpan.FromHours(12)) : s_now;
        var now = At(from.Utc + TimeSpan.FromDays(elapsedDays) + TimeSpan.FromSeconds(offsetSeconds));
        Assert.AreEqual(expired, HostedRules.IsExpired(new HostedOptions { IdleDays = idleDays }, project.Row, now));
    }

    // Days after the creation, which was at noon: the end of the first day is 0.5.
    [TestMethod]
    [DataRow(30, null, 0, 30.5, ArgumentsDisplayName = "Sent once and never again")]
    [DataRow(30, null, 89, 90.0, ArgumentsDisplayName = "A forgotten program: it sends every day, nobody ever asked")]
    [DataRow(30, 10, 100, 100.5, ArgumentsDisplayName = "A forgotten program: it sends every day, somebody asked on day 10")]
    [DataRow(30, 10, 50, 80.5, ArgumentsDisplayName = "It stopped sending before the 90 days were over")]
    [DataRow(30, 10, 5, 40.5, ArgumentsDisplayName = "Asked after it stopped sending")]
    [DataRow(120, null, 119, 120.0, ArgumentsDisplayName = "Sending keeps no shorter than asking does")]
    public void Sending_KeepsAProject_ButNotForEver(int idleDays, int? askedOnDay, int lastSentOnDay, double goesAfterDays)
    {
        var options = new HostedOptions { IdleDays = idleDays };
        var project = HostedRules.Used(Project(), asks: false, After(TimeSpan.FromDays(lastSentOnDay)))!;
        if (askedOnDay is { } day) project = HostedRules.Used(project, asks: true, After(TimeSpan.FromDays(day)))!;
        Assert.IsFalse(HostedRules.IsExpired(options, project.Row, After(TimeSpan.FromDays(goesAfterDays) - TimeSpan.FromSeconds(1))), "One second before");
        Assert.IsTrue(HostedRules.IsExpired(options, project.Row, After(TimeSpan.FromDays(goesAfterDays))), "At that time");
    }

    // nami measures the days of a project in the time it has been running itself; the date is no part of the decision.
    [TestMethod]
    [DataRow(33, ArgumentsDisplayName = "nami was off for 33 days, or the clock jumped ahead by as much")]
    [DataRow(4_000, ArgumentsDisplayName = "Eleven years")]
    [DataRow(-400, ArgumentsDisplayName = "The clock was set back")]
    public void Project_GoesByTheTimeNamiWasRunning_WhateverTheDateIs(int jumpDays)
    {
        (ProjectCount Project, TimeSpan KeptFor)[] projects =
        [
            (Project(), TimeSpan.FromDays(7)),
            (HostedRules.Used(Project(), asks: false, s_now)!, TimeSpan.FromDays(30.5)),
            (HostedRules.Used(Project(), asks: true, s_now)!, TimeSpan.FromDays(30.5))
        ];
        foreach (var (project, keptFor) in projects)
        {
            Assert.IsFalse(HostedRules.IsExpired(s_options, project.Row, Jumped(TimeSpan.Zero)), "The first look after it.");
            Assert.IsFalse(HostedRules.IsExpired(s_options, project.Row, Jumped(keptFor - TimeSpan.FromSeconds(1))), "One second before");
            Assert.IsTrue(HostedRules.IsExpired(s_options, project.Row, Jumped(keptFor)), "It is not kept for ever either.");
        }

        Moment Jumped(TimeSpan ran) => new(s_now.Utc + TimeSpan.FromDays(jumpDays) + ran, s_now.Running + ran);
    }

    [TestMethod]
    [DataRow(true, ArgumentsDisplayName = "Asking")]
    [DataRow(false, ArgumentsDisplayName = "Sending")]
    public void Use_ChangesAProjectOnceADay(bool asks)
    {
        var first = HostedRules.Used(Project(), asks, s_now)!;
        Assert.AreEqual(asks ? (s_now.Day, 0) : (0, s_now.Day), (first.Row.LastAskedDay, first.Row.LastSentDay));
        Assert.AreSame(first, HostedRules.Used(first, asks, After(TimeSpan.FromHours(12) - TimeSpan.FromTicks(1))), "The same day: nothing to store.");
        Assert.AreNotSame(first, HostedRules.Used(first, asks, After(TimeSpan.FromHours(12))), "The next day.");
        Assert.AreSame(first, HostedRules.Used(first, asks, After(TimeSpan.FromDays(-3))), "Time that a hard stop forgot takes no day away.");
    }

    [TestMethod]
    public void UseAndDeletion_AtTheSameTime_TheFirstHolds()
    {
        var late = After(TimeSpan.FromDays(8));

        // Somebody comes after the round has looked at the project and before it has marked it.
        var used = new HostedProject(Project());
        var came = false;
        Assert.IsNull(used.TryChange(count =>
        {
            var ended = HostedRules.Ended(s_options, count, late);
            if (came) return ended;
            came = true;
            Assert.IsNotNull(ended, "Its time was over.");
            Assert.IsTrue(used.TryChange(other => HostedRules.Used(other, asks: true, late)));
            return ended;
        }));
        Assert.IsFalse(used.IsDeleting);

        // The round marks the project after its key was found and before the use is noted.
        var ends = new HostedProject(Project());
        var marked = false;
        Assert.IsNull(ends.TryChange(count =>
        {
            var use = HostedRules.Used(count, asks: true, late);
            if (marked) return use;
            marked = true;
            Assert.IsNotNull(ends.TryChange(other => HostedRules.Ended(s_options, other, late)));
            return use;
        }));
        Assert.IsTrue(ends.IsDeleting);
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
        Assert.AreEqual(4801, allowance.SecondsToWait(s_now, kept: 0.5), "Eighty, for whoever half of it is not meant for.");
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
