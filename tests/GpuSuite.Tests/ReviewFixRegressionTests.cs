using GpuSuite.App.Services;
using GpuSuite.App.ViewModels;
using GpuSuite.Core.Config;
using GpuSuite.Core.Diagnostics;
using GpuSuite.Core.Io;
using GpuSuite.Core.Models;
using GpuSuite.Engine.Automation;
using GpuSuite.Engine.Diagnostics;
using GpuSuite.Engine.Launch;
using GpuSuite.Engine.Orchestration;
using GpuSuite.Engine.Scenes;
using GpuSuite.Engine.Validation;
using GpuSuite.Load;
using GpuSuite.Measurement;
using GpuSuite.Measurement.Synthetic;
using GpuSuite.Reporting;
using Xunit;

namespace GpuSuite.Tests;

/// <summary>Regression locks for the 2026-09-21 code-review honesty fixes: a failed launch must fail
/// honestly (never implicit synthetic), the UI compare must gate FPS on verified settings, a cooler
/// step without measured power must neither settle nor interpolate, and the cooler power badge must
/// be fail-closed. Also the 2026-12-22 fixes: a slow model reply is retried, and a failed warm-up rejects the run.</summary>
public sealed class ReviewFixRegressionTests : IDisposable
{
    private readonly string _originalCwd = Directory.GetCurrentDirectory();

    public void Dispose()
    {
        try { Directory.SetCurrentDirectory(_originalCwd); } catch { }
    }

    private static GameProfile StandaloneProfile(string target) => new()
    {
        Id = "regression-test-game",
        Name = "Regression Test Game",
        CaptureProcessName = "gpusuite-regression-test-proc",
        StartupGraceSeconds = 1,
        Launch = new LaunchSpec { Store = "Standalone", Target = target }
    };

    private static string NonexistentExecutable() => Path.Combine(
        Path.GetTempPath(), "gpusuite-regression-" + Guid.NewGuid().ToString("N"), "game.exe");

    [Fact]
    public void StandaloneLaunchFailureIsHonest()
    {
        using var log = new RunLogger(null, echoToConsole: false);
        var launcher = new GameLauncher(log, simulateOnFailure: false);
        var result = launcher.Launch(StandaloneProfile(NonexistentExecutable()));

        Assert.False(result.Launched);
        Assert.False(result.Simulated);
    }

    [Fact]
    public void StandaloneLaunchSimulatesOnlyWhenExplicitlyOptedIn()
    {
        using var log = new RunLogger(null, echoToConsole: false);
        var launcher = new GameLauncher(log, simulateOnFailure: true);
        var result = launcher.Launch(StandaloneProfile(NonexistentExecutable()));

        Assert.False(result.Launched);
        Assert.True(result.Simulated);
    }

    private static SceneResolutionAggregate Cell(
        string scene, double fps, double low, Dictionary<string, string>? fingerprint) => new()
    {
        GameId = "g",
        SceneId = scene,
        ResolutionName = "1080p",
        AvgFps = fps,
        P1LowFps = low,
        Runs = [new RunResult { Verdict = RunVerdict.Valid, SettingsFingerprint = fingerprint }]
    };

    private static ResultsViewModel ViewModel() =>
        new(new ResultsService(new Workspace(new ConfigService())));

    private static SuiteResultEntry Entry(string name, params SceneResolutionAggregate[] cells) =>
        new(name, name, name, name, new SuiteResult { GpuName = name, Aggregates = [.. cells] });

    [Fact]
    public void UiCompareGatesFpsOnVerifiedSettings()
    {
        var vm = ViewModel();
        vm.ComparisonBaseline = Entry("base",
            Cell("mismatch", 100, 80, new() { ["Quality"] = "Ultra" }),
            Cell("match", 100, 80, new() { ["Quality"] = "Ultra" }));
        vm.ComparisonTarget = Entry("target",
            Cell("mismatch", 110, 88, new() { ["Quality"] = "High" }),
            Cell("match", 110, 88, new() { ["Quality"] = "Ultra" }));

        Assert.Equal(2, vm.ComparisonRows.Count);

        var gated = vm.ComparisonRows.Single(r => r.Label.Contains("· mismatch ·"));
        Assert.Null(gated.FpsDeltaPct);
        Assert.Null(gated.LowDeltaPct);
        Assert.NotNull(gated.SettingsComparisonReason);

        var open = vm.ComparisonRows.Single(r => r.Label.Contains("· match ·"));
        Assert.Equal(10.0, open.FpsDeltaPct!.Value, 6);
        Assert.Equal(10.0, open.LowDeltaPct!.Value, 6);
        Assert.Null(open.SettingsComparisonReason);

        Assert.Contains("suppressed", vm.ComparisonSummary);
    }

    private sealed class FakeLoad : IGpuLoad
    {
        public string GpuName => "Regression Test GPU";
        public double Intensity { get; set; }
        public bool Running { get; private set; }
        public void Start() => Running = true;
        public void Stop() => Running = false;
        public void Dispose() { }
    }

    [Fact]
    public async Task MissingPowerNeverSettlesAndNeverInterpolates()
    {
        double t = 0;
        TelemetrySample? Telemetry()
        {
            t += 0.5;
            return new TelemetrySample { TimeSec = t, GpuTempC = 55.0 };
        }

        using var load = new FakeLoad();
        var runner = new CoolerTestRunner(load, readWatts: () => null, readTelemetry: Telemetry);
        var opt = new CoolerSweepOptions
        {
            FromW = 100,
            ToW = 100,
            StepW = 25,
            ReferencePowerW = 100,
            NoiseLevels = [new CoolerNoiseSetting(30, 50)],
            MinSoak = TimeSpan.Zero,
            MaxSoak = TimeSpan.FromSeconds(3),
            SettleWindow = TimeSpan.FromSeconds(2),
        };

        var result = await runner.RunAsync(opt, onTick: null, CancellationToken.None);

        var level = Assert.Single(result.Levels);
        var step = Assert.Single(level.Steps);
        Assert.False(step.Settled);
        Assert.Null(step.AchievedW);
        Assert.Null(level.RefGpuTempC);
    }

    [Fact]
    public void CoolerPowerBadgeIsFailClosed()
    {
        var gen = new CoolerReportGenerator();
        string empty = gen.Generate(new CoolerSweepResult
        {
            GpuName = "T", Vendor = "V", ReferencePowerW = 250, PowerSource = ""
        });
        Assert.Contains("class=\"badge synth\"", empty);
        Assert.DoesNotContain("badge live", empty);

        string live = gen.Generate(new CoolerSweepResult
        {
            GpuName = "T", Vendor = "V", ReferencePowerW = 250, PowerSource = "Powenetics V2"
        });
        Assert.Contains("class=\"badge live\"", live);
    }

    [Fact]
    public void ExplicitPipelineSimulationDoesNotRequireCaptureProcess()
    {
        var game = new GameProfile
        {
            Id = "synthetic-load",
            Name = "Synthetic Pipeline Test",
            Enabled = true,
            Repeats = 3,
            Launch = new LaunchSpec { Store = "Standalone" },
            Scenes = [new SceneProfile { Id = "fixed-window", Name = "Fixed Window" }]
        };

        var result = new GameReadinessChecker(Path.GetTempPath()).CheckOne(game, new GameCatalog());

        Assert.DoesNotContain(result.Checks,
            check => check.Name == "Capture target" && check.Status == CheckStatus.Blocker);
    }

    [Fact]
    public async Task VisionNavTimeout_IsRetriedInsteadOfEndingTheScript()
    {
        var script = new BotScript { Id = "vision-timeout", Loop = false, VisionGoal = "main menu", Actions = [BotAction.Begin()] };
        var navigator = new TimeoutThenDoneNavigator();
        using var log = new RunLogger(null, echoToConsole: false);
        using var engine = new InputAutomationEngine(log, inject: false) { FastForward = true, Supervisor = navigator };

        var result = await engine.RunAsync(script, TimeSpan.FromSeconds(10), CancellationToken.None);

        Assert.Equal(3, navigator.Calls);
        Assert.False(result.Aborted);
        Assert.NotNull(result.StartOffsetSec);
    }

    [Fact]
    public async Task OnlyAScriptThatDoesNotLoopCanBeCutShort()
    {
        using var log = new RunLogger(null, echoToConsole: false);
        using var engine = new InputAutomationEngine(log, inject: false);
        BotScript Script(bool loop) => new() { Id = "window", Loop = loop, Actions = [BotAction.Begin()] };

        Assert.True((await engine.RunAsync(Script(loop: false), TimeSpan.Zero, CancellationToken.None)).CutShort);
        Assert.False((await engine.RunAsync(Script(loop: true), TimeSpan.Zero, CancellationToken.None)).CutShort);
    }

    // A required OCR gate without an OCR reader aborts before any desktop input is sent.
    private const string GateScript = """{ "id": "warmup", "loop": false, "actions": [{ "type": "WaitForText", "text": "RESUME", "required": true, "durationMs": 1 }] }""";

    [Theory]
    [InlineData(GateScript, 0, "cannot be evaluated")]
    [InlineData(GateScript, -60, "did not finish")]   // cancels the runner's 60 s margin, so no time is left
    [InlineData("{", 0, "JSON")]
    [InlineData(null, 0, "was not found")]
    public async Task FailedWarmup_RejectsTheRunBeforeTheMeasuredCapture(string? scriptJson, int warmupSeconds, string reason)
    {
        string root = Path.Combine(Path.GetTempPath(), $"gpusuite-warmup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            string script = Path.Combine(root, "warmup");
            if (scriptJson is not null) File.WriteAllText(script + ".json", scriptJson);
            var scene = new SceneProfile
            {
                Id = "scene", Kind = SceneKind.BotDriven, CaptureSeconds = 0, ReadinessTimeoutSeconds = 0,
                Warmup = new SceneWarmupConfig { Enabled = true, Script = script, DurationSeconds = warmupSeconds }
            };
            var frames = new RecordingFrameProvider();
            var providers = new ProviderSet { Frames = frames, Power = new SyntheticPowerProvider(), Telemetry = new SyntheticTelemetryProvider() };
            var cfg = new SuiteConfig();
            using var log = new RunLogger(null, echoToConsole: false);

            var run = await new SceneRunner(cfg, new RunValidator(cfg.Validation)).RunAsync(
                new GameProfile { Id = "game" }, scene, null, new Resolution { Name = "1080p", Width = 1920, Height = 1080 }, 1, 1,
                providers, new WorkloadHint(), gameLaunchedOrSimulated: true, realGame: true, gamePid: null,
                "Test GPU", new RunPaths(root, "Test GPU"), log, CancellationToken.None);

            Assert.Equal(RunVerdict.Invalid, run.Verdict);
            // The single-launch path relaunches the game on this phrase, so the retry warms up again.
            string issue = Assert.Single(run.ValidationIssues);
            Assert.StartsWith("Bot navigation aborted", issue);
            Assert.Contains(reason, issue);
            Assert.False(frames.Started);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private sealed class TimeoutThenDoneNavigator : INavSupervisor, IVisionNavigator
    {
        public int Calls { get; private set; }
        public Task<VisionStep?> NextStepAsync(string goal, CancellationToken ct) =>
            ++Calls == 1 ? throw new TaskCanceledException("request timed out") : Task.FromResult<VisionStep?>(new(null, true, "DONE"));
        public Task<string?> SuggestKeyAsync(IReadOnlyList<string> screenText, string goal, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed class RecordingFrameProvider : IFrameCaptureProvider
    {
        private readonly SyntheticFrameProvider _inner = new();
        public bool Started { get; private set; }
        public string Name => _inner.Name;
        public bool IsLive => _inner.IsLive;
        public Task<ISampleSession<FrameSample>> StartAsync(FrameCaptureTarget target, CancellationToken ct)
        {
            Started = true;
            return _inner.StartAsync(target, ct);
        }
    }
}
