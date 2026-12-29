using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using RxVerifyOverlay.Reports;
using Xunit;

namespace RxVerifyOverlay.Tests.Reports;

/// <summary>"Daily Sales + POS": date loop, file names, step order (DailySalesPlan) and the stop-at-first-failure run policy (ReportsCoordinator.RunDailyAsync).</summary>
public class DailySalesPlanTests
{
    private static readonly string Folder = Path.Combine("out", "2026-10");

    public class DateLoopTests
    {
        [Fact]
        public void EnumeratesEveryDayInclusive()
        {
            var days = DailySalesPlan.EnumerateDays(new DateTime(2026, 10, 1), new DateTime(2026, 10, 31));

            Assert.Equal(31, days.Count);
            Assert.Equal(new DateTime(2026, 10, 1), days[0]);
            Assert.Equal(new DateTime(2026, 10, 31), days[^1]);
        }

        [Fact]
        public void ASingleDayRangeIsOneDay()
        {
            Assert.Single(DailySalesPlan.EnumerateDays(new DateTime(2026, 10, 5, 14, 30, 0), new DateTime(2026, 10, 5)));
        }

        [Fact]
        public void CrossesMonthAndLeapYearBoundaries()
        {
            var days = DailySalesPlan.EnumerateDays(new DateTime(2028, 2, 27), new DateTime(2028, 3, 2));

            Assert.Equal(5, days.Count);
            Assert.Equal(new DateTime(2028, 2, 29), days[2]);
        }

        [Fact]
        public void DefaultRangeIsTheLastCompleteMonth()
        {
            var today = new DateTime(2026, 11, 10);

            Assert.Equal(new DateTime(2026, 10, 1), ReportRunPlan.DefaultBegin(today));
            Assert.Equal(new DateTime(2026, 10, 31), ReportRunPlan.DefaultEnd(today));
        }

        [Fact]
        public void RejectsAReversedRange()
        {
            Assert.False(DailySalesPlan.TryValidateRange(new DateTime(2026, 10, 5), new DateTime(2026, 10, 4), out var problem));
            Assert.Contains("before", problem);
            Assert.Empty(DailySalesPlan.Build(new DateTime(2026, 10, 5), new DateTime(2026, 10, 4), Folder, true, true));
        }

        [Fact]
        public void RejectsMoreThanTheDayLimitButAcceptsExactlyTheLimit()
        {
            var begin = new DateTime(2026, 1, 1);

            Assert.True(DailySalesPlan.TryValidateRange(begin, begin.AddDays(DailySalesPlan.MaxDays - 1), out _));
            Assert.False(DailySalesPlan.TryValidateRange(begin, begin.AddDays(DailySalesPlan.MaxDays), out var problem));
            Assert.Contains("limit", problem);
        }
    }

    public class FileNameTests
    {
        [Theory]
        [InlineData(DailyReportKind.Pos, 2026, 10, 3, "POS_10-03-26")]
        [InlineData(DailyReportKind.Sales, 2026, 10, 31, "Sales_10-31-26")]
        [InlineData(DailyReportKind.Sales, 2027, 1, 1, "Sales_01-01-27")]
        public void BaseNameIsTheMacrosPrefixUnderscoreMmDdYy(DailyReportKind kind, int y, int m, int d, string expected)
        {
            Assert.Equal(expected, DailySalesPlan.BaseName(kind, new DateTime(y, m, d)));
            Assert.Equal(expected + ".pdf", DailySalesPlan.FileName(kind, new DateTime(y, m, d)));
        }

        [Fact]
        public void FileNamesAreCultureIndependent()
        {
            var previous = System.Globalization.CultureInfo.CurrentCulture;
            try
            {
                System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("ar-SA");
                Assert.Equal("POS_10-03-26", DailySalesPlan.BaseName(DailyReportKind.Pos, new DateTime(2026, 10, 3)));
            }
            finally
            {
                System.Globalization.CultureInfo.CurrentCulture = previous;
            }
        }

        [Fact]
        public void PathIsTheFolderPlusTheFileName()
        {
            Assert.Equal(Path.Combine(Folder, "Sales_10-03-26.pdf"), DailySalesPlan.FilePath(Folder, DailyReportKind.Sales, new DateTime(2026, 10, 3)));
        }

        [Fact]
        public void DailyNamesNeverCollideWithTheMonthlyReportNames()
        {
            var monthly = ReportRunPlan.BuildFileName(ReportCatalog.FindByKey(ReportCatalog.SalesSummaryKey)!, new DateTime(2026, 10, 1), new DateTime(2026, 10, 31));

            Assert.Equal("10-31-26_Sales Summary.pdf", monthly);
            Assert.NotEqual(monthly, DailySalesPlan.FileName(DailyReportKind.Sales, new DateTime(2026, 10, 31)));
        }
    }

    public class StepPlanTests
    {
        [Fact]
        public void FollowsTheMacroPassOrderAllPosDaysThenAllSalesDays()
        {
            var steps = DailySalesPlan.Build(new DateTime(2026, 10, 1), new DateTime(2026, 10, 3), Folder, includePos: true, includeSales: true);

            Assert.Equal(6, steps.Count);
            Assert.Equal(
                new[] { DailyReportKind.Pos, DailyReportKind.Pos, DailyReportKind.Pos, DailyReportKind.Sales, DailyReportKind.Sales, DailyReportKind.Sales },
                steps.Select(s => s.Kind));
            Assert.Equal(new[] { 1, 2, 3, 1, 2, 3 }, steps.Select(s => s.Day.Day));
            Assert.Equal(new[] { 1, 2, 3, 4, 5, 6 }, steps.Select(s => s.Index));
            Assert.All(steps, s => Assert.Equal(6, s.Total));
        }

        [Fact]
        public void AKindThatIsNotWantedIsAbsent()
        {
            var salesOnly = DailySalesPlan.Build(new DateTime(2026, 10, 1), new DateTime(2026, 10, 2), Folder, includePos: false, includeSales: true);

            Assert.Equal(2, salesOnly.Count);
            Assert.All(salesOnly, s => Assert.Equal(DailyReportKind.Sales, s.Kind));
            Assert.Equal(Path.Combine(Folder, "Sales_10-01-26.pdf"), salesOnly[0].OutputFilePath);
            Assert.Empty(DailySalesPlan.Build(new DateTime(2026, 10, 1), new DateTime(2026, 10, 2), Folder, false, false));
        }

        [Fact]
        public void AFullMonthIsThirtyOneSalesSteps()
        {
            var steps = DailySalesPlan.Build(ReportRunPlan.DefaultBegin(new DateTime(2026, 11, 10)), ReportRunPlan.DefaultEnd(new DateTime(2026, 11, 10)), Folder, false, true);

            Assert.Equal(31, steps.Count);
            Assert.Equal("Sales_10-31-26.pdf", Path.GetFileName(steps[^1].OutputFilePath));
        }

        [Fact]
        public void OnlyAnEmptyPlanIsRefused()
        {
            var both = DailySalesPlan.Build(new DateTime(2026, 10, 1), new DateTime(2026, 10, 1), Folder, true, true);

            Assert.Null(DailySalesPlan.CheckRunnable(both));
            Assert.NotNull(DailySalesPlan.CheckRunnable(Array.Empty<DailyReportStep>()));
        }

        [Fact]
        public void StepDescriptionCarriesCountsReportAndDateOnly()
        {
            var step = DailySalesPlan.Build(new DateTime(2026, 10, 2), new DateTime(2026, 10, 2), Folder, false, true)[0];

            Assert.Equal("[1/1] Sales Summary for 10-02-26", DailySalesPlan.DescribeStep(step));
        }
    }

    public class AltEndFieldTests
    {
        private static readonly ReportCatalogEntry Sales = ReportCatalog.FindByKey(ReportCatalog.SalesSummaryKey)!;
        private static readonly DateTime Day = new(2026, 10, 3);

        [Fact]
        public async Task TheDailyRunSendsBeginAltEEndF12WithTwoTabsOnlyAsTheFallback()
        {
            var driver = new FakeReportDriver();
            var coordinator = new ReportsCoordinator(driver, appLog: _ => { }, runLog: (_, _, _) => { });

            await coordinator.RunDailyAsync(DailySalesPlan.Build(Day, Day, Folder, false, true), _ => { }, CancellationToken.None);
            var item = Assert.Single(driver.Items);
            var plan = ReportParameterKeyPlan.Build(item.Entry, item.Begin, item.End);

            Assert.Equal(
                new[]
                {
                    ReportParameterKeyAction.TypeText("10-03-2026"),
                    ReportParameterKeyAction.AltKey("e", 2),
                    ReportParameterKeyAction.TypeText("10-03-26"),
                    ReportParameterKeyAction.F12()
                },
                plan);
        }

        [Fact]
        public void TheMonthlyPlanKeepsItsTabsAndHasNoAltKey()
        {
            var plan = ReportParameterKeyPlan.Build(Sales, new DateTime(2026, 10, 1), new DateTime(2026, 10, 31));

            Assert.DoesNotContain(plan, a => a.Kind == ReportParameterKeyActionKind.AltKey);
            Assert.Equal(3, plan.Count(a => a.Kind == ReportParameterKeyActionKind.Tab)); // two between the dates, one before F12
            Assert.Null(Sales.EndFieldAccelerator);
        }

        [Fact]
        public void NoF12InTheTestPlanButStillAltE()
        {
            var daily = Sales with { EndFieldAccelerator = "e" };

            var plan = ReportParameterKeyPlan.Build(daily, Day, Day, includeF12: false);

            Assert.DoesNotContain(plan, a => a.Kind == ReportParameterKeyActionKind.F12);
            Assert.Contains(plan, a => a.Kind == ReportParameterKeyActionKind.AltKey);
        }

        [Theory]
        [InlineData("a|r1", "b|r2", true)]        // moved to a different control
        [InlineData("a|r1", "a|r1", false)]       // same control, same place: Alt+e did nothing
        [InlineData("a|r1", "a|r2", true)]        // same description, different rectangle (two look-alike date fields)
        [InlineData(null, "a|r1", true)]
        [InlineData("a|r1", null, false)]         // nothing focused afterwards: not a landing
        [InlineData("a|r1", "", false)]
        public void FocusMoveDecisionDrivesTheTabFallback(string? before, string? after, bool moved)
        {
            Assert.Equal(moved, ReportFocusMove.Moved(before, after));
        }

        [Fact]
        public async Task EveryDailySalesRunUsesAltEForTheEndField()
        {
            var driver = new FakeReportDriver();
            var coordinator = new ReportsCoordinator(driver, appLog: _ => { }, runLog: (_, _, _) => { });
            var steps = DailySalesPlan.Build(new DateTime(2026, 10, 1), new DateTime(2026, 10, 2), Folder, false, true);

            await coordinator.RunDailyAsync(steps, _ => { }, CancellationToken.None);

            Assert.Equal(2, driver.Items.Count);
            Assert.All(driver.Items, i => Assert.Equal("e", i.Entry.EndFieldAccelerator));
            Assert.Null(ReportCatalog.FindByKey(ReportCatalog.SalesSummaryKey)!.EndFieldAccelerator);
        }
    }

    public class RunDailyTests
    {
        private static ReportsCoordinator Coordinator(FakeReportDriver driver) =>
            new(driver, appLog: _ => { }, runLog: (_, _, _) => { });

        private static IReadOnlyList<DailyReportStep> Sales(int fromDay, int toDay) =>
            DailySalesPlan.Build(new DateTime(2026, 10, fromDay), new DateTime(2026, 10, toDay), Folder, false, true);

        [Fact]
        public async Task RunsEachDayWithBeginEqualEndAndTheMacroFileName()
        {
            var driver = new FakeReportDriver();
            var log = new List<string>();

            var summary = await Coordinator(driver).RunDailyAsync(Sales(1, 3), log.Add, CancellationToken.None);

            Assert.Equal(3, summary.Saved);
            Assert.Null(summary.FailedStep);
            Assert.Equal(new[] { "FindMainWindow", "sales-summary", "sales-summary", "sales-summary" }, driver.Calls);
            Assert.Equal(new[] { 1, 2, 3 }, driver.Items.Select(i => i.Begin.Day));
            Assert.All(driver.Items, i => Assert.Equal(i.Begin, i.End));
            Assert.Equal(
                new[] { "Sales_10-01-26.pdf", "Sales_10-02-26.pdf", "Sales_10-03-26.pdf" },
                driver.Items.Select(i => Path.GetFileName(i.OutputFilePath)));
            Assert.Contains(log, l => l.Contains("[2/3] Sales Summary for 10-02-26: OK"));
            Assert.Contains(log, l => l.Contains("Daily run finished: 3 of 3 saved."));
        }

        [Fact]
        public async Task AFailureStopsTheRunAtThatDayAndNamesIt()
        {
            var driver = new FakeReportDriver();
            driver.ResultsByFileName["Sales_10-02-26.pdf"] = ReportRunResult.Failed("Save As window not recognised - stopped without typing", TimeSpan.Zero);
            var log = new List<string>();

            var summary = await Coordinator(driver).RunDailyAsync(Sales(1, 5), log.Add, CancellationToken.None);

            Assert.Equal(1, summary.Saved);
            Assert.Equal(5, summary.Total);
            Assert.Equal(new DateTime(2026, 10, 2), summary.FailedStep!.Day);
            Assert.Equal(2, driver.Items.Count);   // day 3..5 were never attempted
            Assert.Contains(log, l => l.Contains("[2/5] Sales Summary for 10-02-26: FAILED - Save As window not recognised"));
            Assert.Contains(log, l => l.Contains("stopped at Sales Summary for 10-02-26: 1 of 5 saved; the remaining 3 were not run."));
        }

        [Fact]
        public async Task AThrownExceptionAlsoStopsTheRun()
        {
            var driver = new FakeReportDriver();
            driver.ThrowFor[ReportCatalog.SalesSummaryKey] = new InvalidOperationException("boom");

            var summary = await Coordinator(driver).RunDailyAsync(Sales(1, 3), _ => { }, CancellationToken.None);

            Assert.Equal(0, summary.Saved);
            Assert.Equal("boom", summary.FailureReason);
            Assert.Single(driver.Items);
        }

        [Fact]
        public async Task StopBeforeAStepRunsNoFurtherDays()
        {
            var driver = new FakeReportDriver();
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var summary = await Coordinator(driver).RunDailyAsync(Sales(1, 3), _ => { }, cts.Token);

            Assert.True(summary.Stopped);
            Assert.Equal(0, summary.Saved);
            Assert.Empty(driver.Items);
        }

        [Fact]
        public async Task CancellationInsideAReportStopsWithoutCountingItAsFailed()
        {
            var driver = new FakeReportDriver();
            driver.ThrowCancelledFor.Add(ReportCatalog.SalesSummaryKey);

            var summary = await Coordinator(driver).RunDailyAsync(Sales(1, 3), _ => { }, CancellationToken.None);

            Assert.True(summary.Stopped);
            Assert.Null(summary.FailedStep);
        }

        [Fact]
        public async Task PosRunsForEveryDayBeforeAnySalesDayAndUsesThePosFileName()
        {
            var driver = new FakeReportDriver();
            var steps = DailySalesPlan.Build(new DateTime(2026, 10, 1), new DateTime(2026, 10, 2), Folder, true, true);

            var summary = await Coordinator(driver).RunDailyAsync(steps, _ => { }, CancellationToken.None);

            Assert.Equal(4, summary.Saved);
            Assert.Equal(
                new[] { "FindMainWindow", ReportCatalog.PosDailyKey, ReportCatalog.PosDailyKey, ReportCatalog.SalesSummaryKey, ReportCatalog.SalesSummaryKey },
                driver.Calls);
            Assert.Equal(
                new[] { "POS_10-01-26.pdf", "POS_10-02-26.pdf", "Sales_10-01-26.pdf", "Sales_10-02-26.pdf" },
                driver.Items.Select(i => Path.GetFileName(i.OutputFilePath)));
            Assert.All(driver.Items, i => Assert.Equal(i.Begin, i.End));
        }

        [Fact]
        public async Task APosFailureStopsBeforeTheSalesPassAndNamesTheDay()
        {
            var driver = new FakeReportDriver();
            driver.ResultsByFileName["POS_10-02-26.pdf"] = ReportRunResult.Failed("Open Pioneer's Search Drawers screen first - nothing was sent", TimeSpan.Zero);
            var steps = DailySalesPlan.Build(new DateTime(2026, 10, 1), new DateTime(2026, 10, 3), Folder, true, true);
            var log = new List<string>();

            var summary = await Coordinator(driver).RunDailyAsync(steps, log.Add, CancellationToken.None);

            Assert.Equal(1, summary.Saved);
            Assert.Equal(DailyReportKind.Pos, summary.FailedStep!.Kind);
            Assert.Equal(2, driver.Items.Count);
            Assert.DoesNotContain(driver.Items, i => i.Entry.Key == ReportCatalog.SalesSummaryKey);
            Assert.Contains(log, l => l.Contains("stopped at POS Summary for 10-02-26"));
        }

        [Fact]
        public async Task OnlyTheSalesEntryGetsTheAltEEndFieldAccelerator()
        {
            var driver = new FakeReportDriver();
            var steps = DailySalesPlan.Build(new DateTime(2026, 10, 1), new DateTime(2026, 10, 1), Folder, true, true);

            await Coordinator(driver).RunDailyAsync(steps, _ => { }, CancellationToken.None);

            Assert.Null(driver.Items.Single(i => i.Entry.Key == ReportCatalog.PosDailyKey).Entry.EndFieldAccelerator);
            Assert.Equal("e", driver.Items.Single(i => i.Entry.Key == ReportCatalog.SalesSummaryKey).Entry.EndFieldAccelerator);
        }

        [Fact]
        public async Task NoPioneerWindowMeansNothingRuns()
        {
            var driver = new FakeReportDriver { MainWindowFound = false };

            var summary = await Coordinator(driver).RunDailyAsync(Sales(1, 2), _ => { }, CancellationToken.None);

            Assert.Equal(0, summary.Saved);
            Assert.Empty(driver.Items);
            Assert.Contains("main PioneerRx window", summary.FailureReason);
        }
    }

    public class OutputFolderTests
    {
        private const string Downloads = @"C:\Users\Synthetic\Downloads";

        [Theory]
        [InlineData(2026, 10, 31, "2026-10_EOM reports")]
        [InlineData(2027, 1, 31, "2027-01_EOM reports")]
        [InlineData(2026, 12, 1, "2026-12_EOM reports")]
        public void FolderNameIsYearMonthPlusEomReports(int y, int m, int d, string expected)
        {
            Assert.Equal(expected, DailySalesPlan.EomFolderName(new DateTime(y, m, d)));
        }

        [Fact]
        public void DefaultFolderIsDownloadsPlusTheEomName()
        {
            Assert.Equal(Path.Combine(Downloads, "2026-10_EOM reports"), DailySalesPlan.DefaultOutputFolder(new DateTime(2026, 10, 31), Downloads));
        }

        [Fact]
        public void TheFolderUsesTheRangeEndNotTheBegin()
        {
            var steps = DailySalesPlan.Build(new DateTime(2026, 10, 25), new DateTime(2026, 11, 3), DailySalesPlan.DefaultOutputFolder(new DateTime(2026, 11, 3), Downloads), false, true);

            Assert.Contains("2026-11_EOM reports", steps[0].OutputFolder);
        }

        [Fact]
        public void AnUntouchedSaveToBoxMeansTheEomFolder()
        {
            var monthlyDefault = Path.Combine("docs", "Pioneer Reports", "2026-10");
            var eom = Path.Combine(Downloads, "2026-10_EOM reports");

            Assert.Equal(eom, DailySalesPlan.ResolveOutputFolder(monthlyDefault, userChoseFolder: false, new DateTime(2026, 10, 31), Downloads));
            Assert.Equal(eom, DailySalesPlan.ResolveOutputFolder("  ", userChoseFolder: true, new DateTime(2026, 10, 31), Downloads));
            Assert.Equal(eom, DailySalesPlan.ResolveOutputFolder(null, userChoseFolder: true, new DateTime(2026, 10, 31), Downloads));
        }

        [Fact]
        public void AFolderTheUserChoseIsKeptEvenWhenItIsTheMonthlyDefault()
        {
            var monthlyDefault = Path.Combine("docs", "Pioneer Reports", "2026-10");

            Assert.Equal(monthlyDefault, DailySalesPlan.ResolveOutputFolder(monthlyDefault, userChoseFolder: true, new DateTime(2026, 10, 31), Downloads));
            Assert.Equal(Path.Combine("D:", "my reports"), DailySalesPlan.ResolveOutputFolder(Path.Combine("D:", "my reports"), userChoseFolder: true, new DateTime(2026, 10, 31), Downloads));
        }

        [Fact]
        public void TheRealDownloadsFolderEndsWithDownloads()
        {
            Assert.EndsWith("Downloads", DailySalesPlan.UserDownloadsFolder());
        }
    }

    public class PosSummaryPlanTests
    {
        private const int Pid = 1234;

        private static SaveAsCandidate W(string title, long handle, int pid = Pid, string cls = "WindowsForms10.Window.8.app.0", bool visible = true, long owner = 0, int ownerPid = 0) =>
            new(title, cls, pid, new IntPtr(handle), new IntPtr(owner), ownerPid, visible);

        [Fact]
        public void KeysAreTheMacroInOrderWithTheDateTypedTwice()
        {
            var keys = PosSummaryPlan.BuildKeys(new DateTime(2026, 10, 3));

            Assert.Equal(
                new[] { PosKey.Alt, PosKey.Tab, PosKey.Tab, PosKey.TypeDate, PosKey.Tab, PosKey.TypeDate, PosKey.AltO, PosKey.ArrowDown, PosKey.Enter },
                keys.Select(k => k.Key));
            Assert.Equal(new[] { "10-03-26", "10-03-26" }, keys.Where(k => k.Key == PosKey.TypeDate).Select(k => k.Text));
        }

        [Fact]
        public void EveryKeyBeforeTheMenuNeedsTheSearchDrawersWindowAndOnlyTheMenuKeysAlsoAcceptANewPopup()
        {
            var keys = PosSummaryPlan.BuildKeys(new DateTime(2026, 10, 3));

            Assert.All(keys.Take(7), k => Assert.Equal(PosForegroundRule.SearchDrawersWindow, k.Rule));
            Assert.All(keys.Skip(7), k => Assert.Equal(PosForegroundRule.SearchDrawersOrNewPioneerWindow, k.Rule));
            Assert.All(keys, k => Assert.Equal(100, k.SettleMs));
        }

        [Fact]
        public void FindsTheSearchDrawersWindowOfPioneerAndPrefersTheForegroundOne()
        {
            var all = new List<SaveAsCandidate> { W("Rx Queue", 1), W("search drawers", 2), W("Search Drawers", 3) };

            Assert.Equal(new IntPtr(2), PosSummaryPlan.FindSearchDrawers(all, Pid, IntPtr.Zero)!.Value.Handle);
            Assert.Equal(new IntPtr(3), PosSummaryPlan.FindSearchDrawers(all, Pid, new IntPtr(3))!.Value.Handle);
        }

        [Fact]
        public void ASearchDrawersWindowOwnedByPioneerInAnotherProcessCounts()
        {
            var all = new List<SaveAsCandidate> { W("Search Drawers", 3, pid: 99, owner: 1, ownerPid: Pid) };

            Assert.NotNull(PosSummaryPlan.FindSearchDrawers(all, Pid, IntPtr.Zero));
        }

        private const int OtherPid = 24036;
        private const string PioneerExe = "SyntheticPioneer";

        private static SaveAsCandidate WithExe(string title, long handle, int pid, string? exe, long owner = 0, int ownerPid = 0) =>
            new(title, "WindowsForms10.Window.8.app.0", pid, new IntPtr(handle), new IntPtr(owner), ownerPid, true, exe);

        [Fact]
        public void SamePidMatchesByPidRule()
        {
            var all = new List<SaveAsCandidate> { WithExe("Rx Queue", 1, Pid, PioneerExe), WithExe("Search Drawers", 2, Pid, PioneerExe) };

            var match = PosSummaryPlan.FindSearchDrawersMatch(all, Pid, IntPtr.Zero);

            Assert.Equal(new IntPtr(2), match!.Value.Window.Handle);
            Assert.Equal(SearchDrawersMatchRule.Pid, match.Value.Rule);
        }

        [Fact]
        public void DifferentPidWithPioneersExecutableNameMatchesByProcessNameRule()
        {
            var all = new List<SaveAsCandidate> { WithExe("Rx Queue", 1, Pid, PioneerExe), WithExe("Search Drawers", 2, OtherPid, "syntheticpioneer") };

            var match = PosSummaryPlan.FindSearchDrawersMatch(all, Pid, IntPtr.Zero);

            Assert.Equal(new IntPtr(2), match!.Value.Window.Handle);
            Assert.Equal(SearchDrawersMatchRule.ProcessName, match.Value.Rule);
            Assert.Equal("process-name", PosSummaryPlan.DescribeRule(match.Value.Rule));
            Assert.NotNull(PosSummaryPlan.FindSearchDrawers(all, Pid, IntPtr.Zero));
        }

        [Fact]
        public void AWindowOwnedByAPioneerWindowMatchesByOwnerRuleEvenFromAnotherExecutable()
        {
            var all = new List<SaveAsCandidate> { WithExe("Rx Queue", 1, Pid, PioneerExe), WithExe("Search Drawers", 2, OtherPid, "SomethingElse", owner: 1, ownerPid: Pid) };

            var match = PosSummaryPlan.FindSearchDrawersMatch(all, Pid, IntPtr.Zero);

            Assert.Equal(SearchDrawersMatchRule.Owner, match!.Value.Rule);
            Assert.Equal("owner", PosSummaryPlan.DescribeRule(match.Value.Rule));
        }

        [Fact]
        public void AnUnrelatedAppWithTheSameTitleIsRejected()
        {
            var all = new List<SaveAsCandidate> { WithExe("Rx Queue", 1, Pid, PioneerExe), WithExe("Search Drawers", 2, OtherPid, "SomeOtherApp") };

            Assert.Null(PosSummaryPlan.FindSearchDrawersMatch(all, Pid, IntPtr.Zero));
            Assert.Null(PosSummaryPlan.FindSearchDrawers(all, Pid, new IntPtr(2)));
        }

        [Fact]
        public void AnUnknownProcessNameOrUnknownPioneerNameNeverMatchesByName()
        {
            // The other window's name could not be read.
            var noName = new List<SaveAsCandidate> { WithExe("Rx Queue", 1, Pid, PioneerExe), WithExe("Search Drawers", 2, OtherPid, null) };
            Assert.Null(PosSummaryPlan.FindSearchDrawersMatch(noName, Pid, IntPtr.Zero));

            // Pioneer's own name is unknown, so null == null must not count as a match.
            var noPioneerName = new List<SaveAsCandidate> { WithExe("Rx Queue", 1, Pid, null), WithExe("Search Drawers", 2, OtherPid, null) };
            Assert.Null(PosSummaryPlan.FindSearchDrawersMatch(noPioneerName, Pid, IntPtr.Zero));

            // No Pioneer pid at all.
            var noPid = new List<SaveAsCandidate> { WithExe("Search Drawers", 2, OtherPid, PioneerExe) };
            Assert.Null(PosSummaryPlan.FindSearchDrawersMatch(noPid, 0, IntPtr.Zero));
        }

        [Fact]
        public void APioneerOwnedWindowBeatsAProcessNameMatchEvenWhenTheOtherIsInFront()
        {
            var all = new List<SaveAsCandidate>
            {
                WithExe("Search Drawers", 2, OtherPid, PioneerExe),
                WithExe("Search Drawers", 3, Pid, PioneerExe)
            };

            var match = PosSummaryPlan.FindSearchDrawersMatch(all, Pid, new IntPtr(2));

            Assert.Equal(new IntPtr(3), match!.Value.Window.Handle);
            Assert.Equal(SearchDrawersMatchRule.Pid, match.Value.Rule);
        }

        [Fact]
        public void AHiddenProcessNameMatchIsIgnored()
        {
            var hidden = new SaveAsCandidate("Search Drawers", "WindowsForms10.Window.8.app.0", OtherPid, new IntPtr(2), IntPtr.Zero, 0, false, PioneerExe);
            var all = new List<SaveAsCandidate> { WithExe("Rx Queue", 1, Pid, PioneerExe), hidden };

            Assert.Null(PosSummaryPlan.FindSearchDrawersMatch(all, Pid, IntPtr.Zero));
        }

        [Fact]
        public void NotOpenHiddenOrAnotherAppsSearchDrawersIsNotFound()
        {
            Assert.Null(PosSummaryPlan.FindSearchDrawers(new List<SaveAsCandidate>(), Pid, IntPtr.Zero));
            Assert.Null(PosSummaryPlan.FindSearchDrawers(new List<SaveAsCandidate> { W("Search Drawers", 3, visible: false) }, Pid, IntPtr.Zero));
            Assert.Null(PosSummaryPlan.FindSearchDrawers(new List<SaveAsCandidate> { W("Search Drawers", 3, pid: 99) }, Pid, IntPtr.Zero));
            Assert.Null(PosSummaryPlan.FindSearchDrawers(new List<SaveAsCandidate> { W("Search Drawers", 0) }, Pid, IntPtr.Zero));
            Assert.Null(PosSummaryPlan.FindSearchDrawers(new List<SaveAsCandidate> { W("Rx 123 - Patient Name", 3) }, Pid, IntPtr.Zero));
        }

        [Fact]
        public void TheMessageWhenItIsNotOpenIsPlainAndSaysNothingWasSent()
        {
            Assert.Contains("Search Drawers", PosSummaryPlan.OpenSearchDrawersMessage);
            Assert.Contains("Nothing was sent", PosSummaryPlan.OpenSearchDrawersMessage);
        }

        [Fact]
        public void FindsOnlyANewSalesSummaryReportWindowOfPioneer()
        {
            var baseline = new HashSet<IntPtr> { new IntPtr(1), new IntPtr(2) };
            var all = new List<SaveAsCandidate>
            {
                W("Sales Summary Report", 2),                    // existed before the export
                W("Sales Summary Report", 5, pid: 99),           // another app
                W("Something else", 6),
                W("Sales Summary Report", 7),
                W("Sales Summary Report", 8)
            };

            Assert.Equal(new IntPtr(7), PosSummaryPlan.FindReportWindow(all, Pid, baseline, new List<IntPtr>())!.Value.Handle);
            Assert.Equal(new IntPtr(8), PosSummaryPlan.FindReportWindow(all, Pid, baseline, new List<IntPtr> { new IntPtr(7) })!.Value.Handle);
            Assert.Null(PosSummaryPlan.FindReportWindow(all, Pid, null, new List<IntPtr>()));
        }

        private static readonly IntPtr Drawers = new(10);
        private static readonly IntPtr Main = new(1);
        private static readonly HashSet<IntPtr> Baseline = new() { new IntPtr(1), new IntPtr(10) };

        private static bool Allowed(PosForegroundRule rule, SaveAsCandidate? fg, bool titleOk = true, IReadOnlyCollection<IntPtr>? baseline = null) =>
            PosSummaryPlan.KeyTargetAllowed(rule, fg, Drawers, titleOk, Main, Pid, baseline ?? Baseline);

        [Theory]
        [InlineData(PosForegroundRule.SearchDrawersWindow)]
        [InlineData(PosForegroundRule.SearchDrawersOrNewPioneerWindow)]
        public void TheSearchDrawersWindowIsAlwaysAllowedWhileItsTitleStillMatches(PosForegroundRule rule)
        {
            Assert.True(Allowed(rule, W("Search Drawers", 10)));
            Assert.False(Allowed(rule, W("Rx Queue", 10), titleOk: false));
        }

        [Fact]
        public void ANewNonMainPioneerPopupIsAllowedOnlyForTheMenuKeys()
        {
            var popup = W("", 50, cls: "#32768");

            Assert.True(Allowed(PosForegroundRule.SearchDrawersOrNewPioneerWindow, popup));
            Assert.False(Allowed(PosForegroundRule.SearchDrawersWindow, popup));
        }

        [Fact]
        public void PioneersMainWindowNeverGetsAKeyAfterSearchDrawersIsGone()
        {
            var main = W("Rx Queue", 1);

            Assert.False(Allowed(PosForegroundRule.SearchDrawersOrNewPioneerWindow, main));
            Assert.False(Allowed(PosForegroundRule.SearchDrawersWindow, main));
            // even if the main window were not in the baseline
            Assert.False(Allowed(PosForegroundRule.SearchDrawersOrNewPioneerWindow, main, baseline: new HashSet<IntPtr>()));
        }

        [Fact]
        public void WhenSearchDrawersIsTheMainWindowItselfKeysStopOnceItsTitleChanges()
        {
            var sameWindow = W("Rx Queue", 10);
            Assert.True(PosSummaryPlan.KeyTargetAllowed(PosForegroundRule.SearchDrawersWindow, W("Search Drawers", 10), new IntPtr(10), true, new IntPtr(10), Pid, Baseline));
            Assert.False(PosSummaryPlan.KeyTargetAllowed(PosForegroundRule.SearchDrawersOrNewPioneerWindow, sameWindow, new IntPtr(10), false, new IntPtr(10), Pid, Baseline));
        }

        [Fact]
        public void AWindowThatWasAlreadyOpenBeforeTheMenuIsNeverATarget()
        {
            var old = W("Some other screen", 20);

            Assert.False(Allowed(PosForegroundRule.SearchDrawersOrNewPioneerWindow, old, baseline: new HashSet<IntPtr> { new IntPtr(20) }));
            Assert.False(PosSummaryPlan.KeyTargetAllowed(PosForegroundRule.SearchDrawersOrNewPioneerWindow, old, Drawers, true, Main, Pid, null));
        }

        [Fact]
        public void OtherAppsInvisibleAndUnknownForegroundWindowsAreNeverTargets()
        {
            Assert.False(Allowed(PosForegroundRule.SearchDrawersOrNewPioneerWindow, W("Popup", 50, pid: 99)));
            Assert.False(Allowed(PosForegroundRule.SearchDrawersOrNewPioneerWindow, W("Popup", 50, visible: false)));
            Assert.False(Allowed(PosForegroundRule.SearchDrawersOrNewPioneerWindow, null));
            Assert.False(Allowed(PosForegroundRule.SearchDrawersOrNewPioneerWindow, W("Popup", 0)));
        }
    }
}
