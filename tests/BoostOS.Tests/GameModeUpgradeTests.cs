using BoostOS.Core;
using BoostOS.Game;

namespace BoostOS.Tests;

/// <summary>v0.6: heavy apps held to one core, local AI checked, and findings that don't call heat or a quieted hog something else.</summary>
public class GameModeUpgradeTests
{
    private static MatchReport Session(double minutes = 30) =>
        new(new DateTime(2026, 3, 1, 20, 0, 0), minutes, true, 900, 45, 84, 87, 1550, 66, 70, 22, 58, "none")
        {
            SchemaVersion = 5, GpuThermalLimitedPct = 70, GpuThermalBusyPct = 0, GpuBusyPct = 0, GpuLowClockPct = 0,
            GpuHotAfterSec = 95, CpuMhzAvg = 3900, CpuMhzLow = 3800, CpuSamples = 900, PowerPlan = "boostos",
            GpuPowerLimitAvg = 100, GpuPowerDefault = 80, GpuPowerMax = 105, FanDutyAvg = 94, Background = [],
        };

    [Fact]
    public void A_low_clock_while_maxed_out_and_hot_is_heat_not_a_mystery_hold()
    {
        // The real 2026-12-09 session: 1145 MHz, maxed out 23% of the time, slowed by heat in all of those moments.
        var hot = Session(130) with { GpuClock = 1145, GpuUtil = 75, GpuLowClockPct = 30.2, GpuBusyPct = 23.2, GpuThermalBusyPct = 23.2, GpuTempMax = 88 };
        Assert.False(SessionFindings.Held(hot));
        Assert.True(SessionFindings.HeldByHeat(hot));
        var findings = SessionFindings.For(hot);
        Assert.DoesNotContain(findings, f => f.Text.Contains("not heat") || f.Text.Contains("לא חום"));
        var speed = SessionFindings.PlaySection([hot, Session()], null).Checks.Single(c => c.Title is "GPU speed" or "מהירות הכרטיס");
        Assert.Equal(CheckStatus.Ok, speed.Status);
    }

    [Fact]
    public void A_hog_efficiency_mode_only_lowered_is_not_counted_as_handled()
    {
        var hog = new BackgroundApp("qemu-system-x86_64-headless", 48.8);
        var quieted = Session() with { Background = [hog] }; // on Game Mode's known list, so "quieted"
        Assert.Contains(SessionFindings.For(quieted), f => f.Status == "warn" && f.Text.Contains("49"));
        // Said in the scan, but not against the score: Game Mode now holds such an app to one core by itself.
        Assert.Contains(SessionFindings.PlaySection([quieted, Session()], null).Checks, c => c.Status == CheckStatus.Info && c.Value.Contains("Android emulator"));

        var tamed = quieted with { Tamed = [new TamedApp(hog.Name, 48.8, 16.6)] };
        Assert.DoesNotContain(SessionFindings.For(tamed), f => f.Status is "warn" or "bad" && f.Text.Contains("Android"));
        Assert.Contains(SessionFindings.For(tamed), f => f.Status == "ok" && f.Text.Contains("17"));
    }

    [Fact]
    public void A_light_app_Game_Mode_quieted_still_counts_as_handled()
    {
        var light = Session() with { Background = [new BackgroundApp("chrome", 3.4)] };
        Assert.DoesNotContain(SessionFindings.For(light), f => f.Status is "warn" or "bad");
    }

    [Fact]
    public void A_Windows_program_Game_Mode_can_never_hold_is_not_promised_a_hold()
    {
        // Found by the local-AI safety traps: a heavy Windows process (an update worker) must not read "now held to one core".
        var worker = new BackgroundApp("tiworker", 30, OutOfReach: true);
        var played = Session() with { Background = [worker] };
        var check = SessionFindings.PlaySection([played, Session()], null).Checks.Single(c => c.Title is "Background while playing" or "רקע בזמן משחק");
        Assert.Equal(CheckStatus.Warn, check.Status);
        Assert.DoesNotContain("one core", check.Value + check.Advice);
        Assert.DoesNotContain("לליבה אחת", check.Value + check.Advice);

        // The same app recorded as within reach (or an older report without the flag) keeps the promise.
        var app = Session() with { Background = [worker with { OutOfReach = false }] };
        Assert.Equal(CheckStatus.Info, SessionFindings.PlaySection([app, Session()], null).Checks.Single(c => c.Title is "Background while playing" or "רקע בזמן משחק").Status);
        var old = Session() with { Background = [worker with { OutOfReach = null }] };
        Assert.Equal(CheckStatus.Info, SessionFindings.PlaySection([old, Session()], null).Checks.Single(c => c.Title is "Background while playing" or "רקע בזמן משחק").Status);
    }

    private static ProcessInfo.Entry Proc(int pid, string name = "emulator") => new(pid, name, 1000 + pid, 0) { SessionId = 1 };

    [Fact]
    public void Only_an_app_heavy_two_looks_in_a_row_is_held_and_the_next_look_records_the_change()
    {
        BackgroundThrottle.ResetStreaks();
        var pinned = new List<int>();
        long? Pin(ProcessInfo.Entry e) { pinned.Add(e.Pid); return 0xFFF; }
        var all = new List<BackgroundThrottle.Throttled> { new(7, 1007, "emulator", 32), new(8, 1008, "spiky", 32) };
        var heavy = BackgroundThrottle.TameShare + 10;

        // Look 1: both heavy. Look 2: the spiky one calmed down. Look 3: the spiky one is heavy again (streak restarts).
        Assert.Empty(BackgroundThrottle.Tame([], all, [new(Proc(7), heavy), new(Proc(8, "spiky"), heavy)], Pin, _ => true));
        var held = BackgroundThrottle.Tame([], all, [new(Proc(7), heavy), new(Proc(8, "spiky"), 1)], Pin, _ => true);
        Assert.Equal([7], held.Select(t => t.Pid));
        Assert.Empty(BackgroundThrottle.Tame([], all, [new(Proc(7), 16.6), new(Proc(8, "spiky"), heavy)], Pin, _ => true));

        Assert.Equal([7], pinned);
        var emulator = all.Single(t => t.Pid == 7);
        Assert.Equal(0xFFF, emulator.OldAffinity);
        Assert.Equal(Math.Round(heavy, 1), emulator.TamedFrom);
        Assert.Equal(16.6, emulator.TamedTo);
        Assert.Null(all.Single(t => t.Pid == 8).OldAffinity);
        Assert.Equal(2, all.Count); // updated in place, never a second entry for the same process
    }

    [Fact]
    public void An_app_Game_Mode_may_not_touch_is_never_held()
    {
        BackgroundThrottle.ResetStreaks();
        var all = new List<BackgroundThrottle.Throttled> { new(9, 1009, "discord", 32) };
        var loads = new List<BackgroundThrottle.Load> { new(Proc(9, "discord"), 60) };
        for (var i = 0; i < 3; i++)
            Assert.Empty(BackgroundThrottle.Tame([], all, loads, _ => 0xFFF, _ => false));
    }

    [Fact]
    public void The_last_core_is_its_two_threads()
    {
        Assert.Equal(0xC00, BackgroundThrottle.LastCoreMask(12));
        Assert.Equal(0x2, BackgroundThrottle.LastCoreMask(2));
        Assert.Equal(unchecked((long)0xC000000000000000), BackgroundThrottle.LastCoreMask(64));
    }

    [Theory]
    [InlineData("llama-server.exe", @"D:\AI\llama-server.exe -m D:\AI\models\gemma-4-26B-A4B-it-UD-Q4_K_M.gguf --port 8086 -ngl 99 --n-cpu-moe 30", true)]
    [InlineData("llama-server.exe", @"D:\AI\llama-server.exe -m D:\AI\bge-m3-q8_0.gguf --embedding --pooling cls -ngl 0 -t 4", false)]
    [InlineData("llama-server.exe", @"llama-server.exe -m x.gguf -ngl 0", false)]
    [InlineData("ollama.exe", @"ollama.exe serve", false)]
    [InlineData("ollama.exe", @"ollama.exe runner --model C:\x --port 5000", true)]
    public void Local_ai_on_the_card_is_read_from_the_command_line(string name, string cmd, bool onCard) =>
        Assert.Equal(onCard, LocalAi.OnCard(name, cmd));

    [Fact]
    public void Local_ai_is_named_by_its_model()
    {
        Assert.Equal("llama-server (gemma-4-26B-A4B)", LocalAi.Label("llama-server.exe", @"x.exe -m D:\AI\models\gemma-4-26B-A4B-it-UD-Q4_K_M.gguf --port 8086"));
        Assert.Equal("Ollama", LocalAi.Label("ollama.exe", "ollama.exe runner"));
    }
}
