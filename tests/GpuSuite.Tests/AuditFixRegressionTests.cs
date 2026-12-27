using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using GpuSuite.Authoring;
using GpuSuite.Core.Config;
using GpuSuite.Core.Diagnostics;
using GpuSuite.Core.Io;
using GpuSuite.Core.Models;
using GpuSuite.Core.Stats;
using GpuSuite.Engine.Automation;
using GpuSuite.Engine.Profiles;
using GpuSuite.Engine.Scenes;
using GpuSuite.Load;
using GpuSuite.Measurement;
using GpuSuite.Measurement.Real;
using GpuSuite.Measurement.Real.Powenetics;
using GpuSuite.Reporting;
using Xunit;

namespace GpuSuite.Tests;

/// <summary>Regression tests for the audit fixes across Core, Measurement, Engine, Load, Authoring, and Reporting.</summary>
public sealed class AuditFixRegressionTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "GpuSuiteAuditReg_" + Guid.NewGuid().ToString("N"));
    public AuditFixRegressionTests() => Directory.CreateDirectory(_temp);

    public void Dispose()
    {
        if (Directory.Exists(_temp))
            try { Directory.Delete(_temp, recursive: true); } catch { }
    }

    // ---- 1. SceneRunner trimming fails closed & honors shifted windows ----

    [Fact]
    public void TrimFramesAndTrimByTime_FailClosedWhenWindowEmpty()
    {
        var frames = new[] { new FrameSample(1.0, 16.0), new FrameSample(2.0, 16.0) };
        var power = new[] { new PowerSample { TimeSec = 1.0, GpuTotalW = 200 }, new PowerSample { TimeSec = 2.0, GpuTotalW = 210 } };

        Assert.Empty(SceneRunner.TrimFrames(frames, 10.0, 20.0));
        Assert.Empty(SceneRunner.TrimFrames(frames, 5.0, 1.0));
        Assert.Empty(SceneRunner.TrimByTime(power, 10.0, 20.0, p => p.TimeSec));
        Assert.Empty(SceneRunner.TrimByTime(power, 5.0, 1.0, p => p.TimeSec));
    }

    [Fact]
    public void TrimByTime_WithWarmupOffset_ExcludesWarmupSamples()
    {
        // Warm-up occupies 0..60s at 120W; measured window starts after warm-up (offset=60s) at 300W.
        var power = new List<PowerSample>
        {
            new() { TimeSec = 10, GpuTotalW = 120 },
            new() { TimeSec = 55, GpuTotalW = 120 },
            new() { TimeSec = 65, GpuTotalW = 300 },
            new() { TimeSec = 80, GpuTotalW = 305 },
            new() { TimeSec = 95, GpuTotalW = 110 }
        };
        const double offset = 60.0;
        var measured = SceneRunner.TrimByTime(power, offset + 5.0, offset + 25.0, p => p.TimeSec);

        Assert.Equal(2, measured.Count);
        Assert.All(measured, s => Assert.True(s.GpuTotalW >= 300));
    }

    // ---- 2. Reporting integrity: Cooler, HTML, SVG ----

    [Fact]
    public void CoolerReportGenerator_OmitsStepsWithoutMeasuredAchievedPower()
    {
        var result = new CoolerSweepResult
        {
            GpuName = "Test GPU",
            Vendor = "NVIDIA",
            ReferencePowerW = 200,
            PowerSource = "Powenetics V2",
            Levels =
            [
                new CoolerNoiseLevel
                {
                    TargetDba = 35,
                    FanPercent = 50,
                    Steps =
                    [
                        new CoolerStep { TargetW = 100, AchievedW = null, GpuTempC = 55, Settled = false },
                        new CoolerStep { TargetW = 200, AchievedW = null, GpuTempC = 70, Settled = false }
                    ]
                }
            ]
        };

        string html = new CoolerReportGenerator().Generate(result);
        // No measured X coordinates exist, so MultiLineXY must render an empty <svg/> rather than plotting TargetW.
        Assert.Contains("<svg/></figure>", html);
        Assert.DoesNotContain("<circle ", html);
    }

    [Fact]
    public void HtmlReportGenerator_WithholdsSyntheticPowerInBarsComparisonAndPerRun_AndClosesTableBeforeAdvisory()
    {
        var synthMeta = new PowerMeasurementMetadata { Kind = PowerMeasurementKind.Synthetic, Scope = "synthetic" };
        var run = new RunResult
        {
            RepeatIndex = 1,
            Verdict = RunVerdict.Valid,
            FrameSource = DataSourceMode.Live,
            PowerSource = DataSourceMode.Synthetic,
            TelemetrySource = DataSourceMode.Live,
            Frames = new FrameStats { AvgFps = 100, P1LowFps = 80 },
            Power = new PowerStats { AvgGpuPowerW = 333, PeakGpuPowerW = 350, Measurement = synthMeta }
        };
        var aggA = new SceneResolutionAggregate
        {
            GameId = "g1", SceneId = "s1", VariantId = "as-set", VariantName = "As-Set",
            ResolutionName = "4K", ValidRuns = 1, TotalRuns = 1,
            AvgFps = 100, P1LowFps = 80, AvgGpuPowerW = 333, PeakGpuPowerW = 350,
            PowerMeasurement = synthMeta, Runs = [run]
        };
        var aggB = new SceneResolutionAggregate
        {
            GameId = "g1", SceneId = "s1", VariantId = "rt", VariantName = "RT",
            ResolutionName = "4K", ValidRuns = 1, TotalRuns = 1,
            AvgFps = 80, P1LowFps = 60, AvgGpuPowerW = 344, PeakGpuPowerW = 360,
            PowerMeasurement = synthMeta, Runs = [run]
        };
        var suite = new SuiteResult
        {
            GpuName = "Test GPU",
            Aggregates = [aggA, aggB],
            GameOutcomes =
            [
                new GameOutcome
                {
                    GameId = "g1", Name = "Game One", Status = GameStatus.Failed,
                    FailureClass = FailureClass.Crash, Reason = "boom",
                    AdvisoryCause = "driver reset", AdvisoryConfidence = "medium"
                }
            ]
        };

        string html = new HtmlReportGenerator().Generate(suite);

        Assert.DoesNotContain("333 W", html);
        Assert.DoesNotContain("344 W", html);
        Assert.DoesNotContain(">333<", html);
        Assert.DoesNotContain(">344<", html);
        int tbodyEnd = html.IndexOf("</tbody></table>", StringComparison.Ordinal);
        int advisoryPos = html.IndexOf("Custom AI (advisory):", StringComparison.Ordinal);
        Assert.True(tbodyEnd > 0 && advisoryPos > tbodyEnd, "Advisory note must appear outside <tbody></table>.");
    }

    [Fact]
    public void SvgCharts_HandlesNonFiniteNegativeAndFlatDataSafely()
    {
        string bars = SvgCharts.HBars([
            new SvgCharts.Bar("A", double.NaN, "—", "#5b8def"),
            new SvgCharts.Bar("B", -42, "-42", "#46c08a"),
            new SvgCharts.Bar("C", double.PositiveInfinity, "inf", "#e0a13a"),
            new SvgCharts.Bar("D", 100, "100", "#d36b6b")
        ]);
        Assert.DoesNotContain("NaN", bars);
        Assert.DoesNotContain("Infinity", bars);
        Assert.DoesNotContain("width=\"-", bars);

        string line = SvgCharts.Line([double.NaN, 10.0, 10.0, double.PositiveInfinity]);
        Assert.DoesNotContain("NaN", line);
        Assert.DoesNotContain("Infinity", line);

        string xy = SvgCharts.MultiLineXY([
            new SvgCharts.XySeries("S", [(double.NaN, 50), (100, 60), (200, 70), (250, double.PositiveInfinity)], "#5b8def")
        ], "W", "C");
        Assert.DoesNotContain("NaN", xy);
        Assert.DoesNotContain("Infinity", xy);
    }

    // ---- 3. Cooler interpolation, settle freshness, and PowerController fresh reader ----

    [Fact]
    public void InterpolateStrict_RefusesOutOfRangeClampingAndUnsettledSteps()
    {
        var steps = new List<CoolerStep>
        {
            new() { TargetW = 100, AchievedW = 100, GpuTempC = 50, Settled = true },
            new() { TargetW = 200, AchievedW = 200, GpuTempC = 70, Settled = true },
            new() { TargetW = 300, AchievedW = 300, GpuTempC = 90, Settled = false } // unsettled!
        };

        Assert.Equal(60.0, CoolerTestRunner.InterpolateStepField(steps, 150, s => s.GpuTempC)!.Value, 3);
        Assert.Null(CoolerTestRunner.InterpolateStepField(steps, 50, s => s.GpuTempC));   // below min
        Assert.Null(CoolerTestRunner.InterpolateStepField(steps, 250, s => s.GpuTempC));  // above settled max (300W unsettled)
    }

    private sealed class StubPowerSession : ISampleSession<PowerSample>
    {
        private readonly List<PowerSample> _samples = new();
        public DataSourceMode Mode => DataSourceMode.Live;
        public int SampleCount => _samples.Count;
        public PowerSample? Latest => _samples.Count > 0 ? _samples[^1] : null;
        public void Push(double w) => _samples.Add(new PowerSample { TimeSec = _samples.Count * 0.1, GpuTotalW = w });
        public Task<IReadOnlyList<PowerSample>> StopAsync() => Task.FromResult<IReadOnlyList<PowerSample>>(_samples.ToList());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task CreateFreshPowerReader_ReturnsNullWhenSessionStopsUpdating()
    {
        var session = new StubPowerSession();
        var reader = PowerController.CreateFreshPowerReader(session, TimeSpan.FromMilliseconds(120));

        Assert.Null(reader());
        session.Push(215.5);
        Assert.Equal(215.5, reader());
        await Task.Delay(180);
        Assert.Null(reader());
        session.Push(220.0);
        Assert.Equal(220.0, reader());
    }

    private sealed class FakeCoolerLoad : IGpuLoad
    {
        public string GpuName => "Fake";
        public double Intensity { get; set; }
        public bool Running { get; private set; }
        public void Start() => Running = true;
        public void Stop() => Running = false;
        public void Dispose() { }
    }

    [Fact]
    public async Task CoolerTestRunner_DoesNotSettleWhenPowerDropsOutMidWindow()
    {
        int tick = 0;
        double? ReadWatts() => ++tick <= 1 ? 150.0 : null;
        double telT = 0;
        TelemetrySample ReadTel() { telT += 1.0; return new TelemetrySample { TimeSec = telT, GpuTempC = 60.0 }; }

        using var load = new FakeCoolerLoad();
        var runner = new CoolerTestRunner(load, ReadWatts, ReadTel);
        var opt = new CoolerSweepOptions
        {
            FromW = 150, ToW = 150, StepW = 25, ReferencePowerW = 150,
            NoiseLevels = [new CoolerNoiseSetting(30, 50)],
            MinSoak = TimeSpan.FromSeconds(1),
            MaxSoak = TimeSpan.FromSeconds(4),
            SettleWindow = TimeSpan.FromSeconds(2),
            ThermalTelemetryGrace = TimeSpan.FromSeconds(10)
        };

        var result = await runner.RunAsync(opt, onTick: null, CancellationToken.None);
        var step = Assert.Single(Assert.Single(result.Levels).Steps);
        Assert.False(step.Settled);
    }

    // ---- 4. PresentMon active session protection, LHM power priority, Powenetics burst spacing, MeasurementFactory ----

    [Fact]
    public void PresentMonCleanup_ProtectsActiveSessionsOwnedByCurrentProcess()
    {
        const string query = "GpuSuite_100_1 Trace Running\r\nGpuSuite_100_2 Trace Running\r\n" +
                             "GpuSuite_200_3 Trace Running\r\nGpuSuite_300_4 Trace Running\r\n";
        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "GpuSuite_100_2" };

        var stale = PresentMonFrameProvider.FindStaleSuiteSessions(
            query, currentPid: 100, processExists: pid => pid == 200, activeSessions: active);

        Assert.Equal(new[] { "GpuSuite_100_1", "GpuSuite_300_4" }, stale);
    }

    [Fact]
    public void LhmTelemetry_SelectPreferredBoardPowerW_PrioritizesTotalAndIgnoresNonFinite()
    {
        var sensors = new (string Name, float Value)[]
        {
            ("GPU Package", 260f),
            ("GPU Total", float.NaN),
            ("GPU Board Power", 275f),
            ("GPU TGP", 250f),
            ("GPU Total Power", -10f)
        };
        Assert.Equal(275.0, LhmTelemetryProvider.SelectPreferredBoardPowerW(sensors));

        var withTotal = sensors.Append(("GPU Total Board", 285f));
        Assert.Equal(285.0, LhmTelemetryProvider.SelectPreferredBoardPowerW(withTotal));
    }

    [Fact]
    public void PoweneticsBurstTimestamps_PreserveConfiguredDecimationRate()
    {
        double lastFrame = double.NegativeInfinity;
        double lastKept = double.NegativeInfinity;
        int kept = 0;

        // Simulate 100ms of 1 kHz data arriving in 10 bursts of 10 frames (10ms USB batching), decimated to 5ms.
        for (int b = 1; b <= 10; b++)
        {
            double batchEnd = b * 0.010;
            var ts = PoweneticsSerialClient.AssignBurstTimestamps(batchEnd, 10, lastFrame);
            Assert.Equal(10, ts.Length);
            for (int i = 1; i < ts.Length; i++) Assert.True(ts[i] >= ts[i - 1]);
            lastFrame = ts[^1];
            foreach (double t in ts)
                if (PoweneticsSerialClient.KeepSample(t, ref lastKept, 0.005)) kept++;
        }

        // With 100ms at 5ms decimation we expect ~20 samples (previously burst collapse kept at most 10).
        Assert.InRange(kept, 18, 21);
    }

    [Fact]
    public void MeasurementFactory_ForbidRtssAlwaysBeatsLateRtss()
    {
        var cfg = new SuiteConfig { ForceSyntheticFrames = true, FrameProvider = "rtss" };
        using var factory = new MeasurementFactory(cfg);

        bool ready = factory.PrepareFrameBackend("rtss", forbidRtss: true, lateRtss: true, out string detail);

        Assert.True(ready);
        Assert.Contains("PresentMon pinned", detail);
        Assert.DoesNotContain("late RTSS staged", detail);
    }

    // ---- 5. RawCsv & Statistics non-finite guards ----

    [Fact]
    public void RawCsvAndStatistics_FilterNonFiniteValues()
    {
        string path = Path.Combine(_temp, "frames.csv");
        RawCsv.WriteFrames(path, [
            new FrameSample(0.01, 10.0),
            new FrameSample(double.PositiveInfinity, double.NaN) { GpuBusyMs = double.NegativeInfinity },
            new FrameSample(0.02, 20.0)
        ]);
        string csv = File.ReadAllText(path);
        Assert.DoesNotContain("Infinity", csv);
        Assert.DoesNotContain("NaN", csv);

        var stats = Statistics.ComputeFrameStats([
            new FrameSample(0.01, 10.0),
            new FrameSample(0.02, double.PositiveInfinity),
            new FrameSample(0.03, double.NaN),
            new FrameSample(0.04, 10.0)
        ]);
        Assert.Equal(2, stats.FrameCount);
        Assert.Equal(100.0, stats.AvgFps, 3);
        Assert.Equal(20.0, Statistics.Avg([10.0, double.PositiveInfinity, 30.0, double.NaN]));
        Assert.Equal(30.0, Statistics.Max([10.0, double.PositiveInfinity, 30.0]));
        Assert.Equal(10.0, Statistics.Min([10.0, double.NegativeInfinity, 30.0]));
    }

    // ---- 6. ProfilePackManager streaming extraction budget ----

    [Fact]
    public void ProfilePackExtractSafely_EnforcesActualDecompressedByteBudget()
    {
        string zipPath = Path.Combine(_temp, "big.zip");
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("payload.txt", CompressionLevel.SmallestSize);
            using var s = entry.Open();
            byte[] zeros = new byte[4096];
            s.Write(zeros, 0, zeros.Length);
        }

        string dest = Path.Combine(_temp, "extract");
        Directory.CreateDirectory(dest);
        Assert.Throws<InvalidDataException>(() =>
            ProfilePackManager.ExtractSafely(zipPath, dest, maxEntries: 10, maxEntryBytes: 1024, maxArchiveBytes: 2048));
    }

    // ---- 7. VisionNavSupervisor Anthropic thinking + response parsing + loopback ----

    [Fact]
    public void VisionNavSupervisor_AnthropicThinkingSetsValidMaxTokensAndSkipsThinkingBlocks()
    {
        var bodyLow = VisionNavSupervisor.BuildAnthropicRequestBody("claude-sonnet-4-20250514", "goal", "AQID", "low");
        Assert.True((int)bodyLow["max_tokens"] > 1024);
        Assert.False(bodyLow.ContainsKey("temperature"));
        Assert.True(bodyLow.ContainsKey("thinking"));

        var bodyNone = VisionNavSupervisor.BuildAnthropicRequestBody("claude-sonnet-4-20250514", "goal", "AQID", "none");
        Assert.Equal(32, (int)bodyNone["max_tokens"]);
        Assert.True(bodyNone.ContainsKey("temperature"));
        Assert.False(bodyNone.ContainsKey("thinking"));

        string anthropicJson = JsonSerializer.Serialize(new
        {
            content = new object[]
            {
                new { type = "thinking", thinking = "The Start button is highlighted." },
                new { type = "text", text = "CONFIRM" }
            }
        });
        Assert.Equal("CONFIRM", VisionNavSupervisor.ExtractDecisionText(VisionNavSupervisor.VisionApiProvider.Anthropic, anthropicJson));
        Assert.Null(VisionNavSupervisor.ExtractDecisionText(VisionNavSupervisor.VisionApiProvider.OpenAi, "{\"choices\":[]}"));
        Assert.True(VisionNavSupervisor.IsLoopbackEndpoint("http://[::1]:11434"));
        Assert.True(VisionNavSupervisor.IsLoopbackEndpoint("http://localhost:11434"));
        Assert.False(VisionNavSupervisor.IsLoopbackEndpoint("http://192.0.2.10:11434"));
    }

    // ---- 8. BoundedProcess timeout & caller cancellation ----

    [Fact]
    public async Task BoundedProcess_CapturesOutput_EnforcesTimeout_AndPropagatesCancellation()
    {
        var okPsi = new ProcessStartInfo("dotnet", "--version");
        var ok = await BoundedProcess.RunAsync(okPsi, TimeSpan.FromSeconds(10));
        Assert.True(ok.Started);
        Assert.False(ok.TimedOut);
        Assert.Equal(0, ok.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(ok.StandardOutput));

        var slowPsi = new ProcessStartInfo("powershell.exe");
        slowPsi.ArgumentList.Add("-NoProfile");
        slowPsi.ArgumentList.Add("-NonInteractive");
        slowPsi.ArgumentList.Add("-WindowStyle");
        slowPsi.ArgumentList.Add("Hidden");
        slowPsi.ArgumentList.Add("-Command");
        slowPsi.ArgumentList.Add("Start-Sleep -Seconds 15");
        var timedOut = await BoundedProcess.RunAsync(slowPsi, TimeSpan.FromMilliseconds(350));
        Assert.True(timedOut.TimedOut);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        var cancelPsi = new ProcessStartInfo("powershell.exe");
        cancelPsi.ArgumentList.Add("-NoProfile");
        cancelPsi.ArgumentList.Add("-NonInteractive");
        cancelPsi.ArgumentList.Add("-WindowStyle");
        cancelPsi.ArgumentList.Add("Hidden");
        cancelPsi.ArgumentList.Add("-Command");
        cancelPsi.ArgumentList.Add("Start-Sleep -Seconds 15");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => BoundedProcess.RunAsync(cancelPsi, TimeSpan.FromSeconds(10), cts.Token));
    }

    // ---- 9. DraftPackService SaveBot transactional rename ----

    [Fact]
    public void DraftPackService_SaveBotRename_UpdatesPersistedAndInMemoryProfilesTransactionally()
    {
        string draftRoot = Path.Combine(_temp, "draft");
        string profilesRoot = Path.Combine(_temp, "bundled");
        Directory.CreateDirectory(profilesRoot);
        var svc = new DraftPackService(() => [profilesRoot]);
        var project = svc.Create(draftRoot, new ProfilePackManifest
        {
            Id = "test.pack",
            Name = "Test Pack",
            Version = "1.0.0",
            MinimumEngineVersion = "0.1.0"
        });
        var bot = svc.CreateBot(project, "old_bot", "nav");
        var profile = svc.GetProfiles(project).Single();
        profile.Profile.Scenes.Add(new SceneProfile { Id = "s1", Name = "S1", BotScript = "old_bot" });
        profile = svc.SaveProfile(project, profile);

        var inMem = svc.GetProfiles(project);
        bot.Bot.Id = "new_bot";
        var renamed = svc.SaveBot(project, bot, previousId: "old_bot", inMemoryProfiles: inMem);

        Assert.Equal("new_bot", renamed.Bot.Id);
        Assert.False(File.Exists(Path.Combine(draftRoot, "bots", "old_bot.json")));
        Assert.True(File.Exists(Path.Combine(draftRoot, "bots", "new_bot.json")));
        Assert.Equal("new_bot", Assert.Single(inMem).Profile.Scenes[^1].BotScript);
        Assert.Equal("new_bot", Assert.Single(svc.GetProfiles(project)).Profile.Scenes[^1].BotScript);
    }
}
