using System.Globalization;
using BoostOS.Core;
using BoostOS.Tuning;
using static BoostOS.Core.CheckStatus;
using static BoostOS.Core.I18n;

namespace BoostOS.Diagnostics;

internal static class GpuCheck
{
    private const string Fields = "name,driver_version,memory.total,pcie.link.gen.current,pcie.link.gen.max,pcie.link.width.current,pcie.link.width.max," +
                                  "temperature.gpu,power.draw,enforced.power.limit,power.max_limit,clocks.max.graphics,pstate,utilization.gpu";

    public static Section Run(Facts facts)
    {
        var checks = new List<Check>();

        foreach (var name in facts.GpuNames)
            checks.Add(new(L("כרטיס גרפי", "Graphics card"), name, Info));

        var smi = FindNvidiaSmi();
        var line = smi is null ? null : Shell.Run(smi, $"--query-gpu={Fields} --format=csv,noheader,nounits")?.Split('\n')[0];
        if (line is null)
        {
            if (facts.HasNvidia)
                checks.Add(new(L("נתוני NVIDIA", "NVIDIA data"), L("לא זמינים", "Unavailable"), Warn,
                    L("לא מצאתי את nvidia-smi. בדרך כלל זה אומר שהדרייבר לא הותקן עד הסוף.", "nvidia-smi is missing. That usually means the driver didn't install fully.")));
            return new Section("gpu", L("כרטיס מסך", "Graphics"), "gpu", checks);
        }

        var v = line.Split(',').Select(s => s.Trim()).ToArray();
        string F(int i) => i < v.Length ? v[i] : "";
        double? N(int i) => double.TryParse(F(i), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

        checks.Add(new(L("דרייבר NVIDIA", "NVIDIA driver"), F(1), Info,
            L("אפשר לבדוק אם יש גרסה חדשה באפליקציית NVIDIA. גרסה חדשה לא תמיד עדיפה: אם המשחק יציב, אין חובה לעדכן.",
              "The NVIDIA app shows whether a newer driver exists. Newer isn't always better: if the game is stable, there's no need to update.")));
        if (N(2) is { } vram) checks.Add(new(L("זיכרון גרפי", "Video memory"), $"{vram / 1024:0.#} GB", Info));

        AddProfileCheck(checks);
        AddFrameCapCheck(checks);
        AddRestingCheck(checks, F(12), N(13), N(8), N(7));

        if (N(5) is { } width && N(6) is { } maxWidth)
            checks.Add(width >= maxWidth
                ? new(L("חיבור PCIe", "PCIe link"), $"x{width} · Gen {F(3)} · {L("מלא", "full")}", Ok)
                : new(L("חיבור PCIe", "PCIe link"), $"x{width} · {L($"מתוך x{maxWidth} אפשריים", $"of x{maxWidth} possible")}", Warn,
                    L("הכרטיס מחובר בפחות נתיבים ממה שהוא תומך. במחשב נייח כדאי לבדוק שהוא בחריץ העליון.", "The card runs on fewer lanes than it supports. On a desktop, check it sits in the top slot.")));

        if (N(7) is { } temp)
        {
            var t = L("טמפרטורה עכשיו", "Temperature now");
            checks.Add(temp switch
            {
                < 70 => new(t, $"{temp:0}°C", Ok),
                < 85 => new(t, $"{temp:0}°C", Warn, L("חם יחסית למצב בלי משחק. כדאי לנקות אבק מהמאווררים ולהשאיר מרווח מתחת ללפטופ.", "Warm for an idle GPU. Clean the fans and leave room under the laptop.")),
                _ => new(t, $"{temp:0}°C", Bad, L("חם מדי. הכרטיס יוריד מהירות (throttling) באמצע משחק.", "Too hot. The card will throttle mid-match.")),
            });
        }

        // The enforced limit against the card's base and its Dynamic Boost ceiling tells the laptop's mode.
        var (enforced, basePower, maxPower) = PowerLimits();
        if ((enforced ?? N(9)) is { } limit && (maxPower ?? N(10)) is { } maxLimit)
        {
            var powerTitle = L("הספק מקסימלי (TGP)", "Power limit (TGP)");
            var value = $"{limit:0}W · {L($"מתוך {maxLimit:0}W", $"of {maxLimit:0} W")}";
            checks.Add(PowerCheck.GpuBelowFullPower(limit, basePower, maxLimit) == true
                ? new(powerTitle, value, Warn,
                    L($"הכרטיס עומד על ההספק הבסיסי שלו ({basePower:0}W) בלי Dynamic Boost. ככה נראים המצבים השקטים והחסכוניים של תוכנת הלפטופ; במצב Performance הוא מקבל עד {maxLimit:0}W.",
                      $"The card sits at its base power ({basePower:0} W) without Dynamic Boost. That's what the laptop app's quiet and power-saving modes look like; in Performance it gets up to {maxLimit:0} W."))
                : new(powerTitle, value, Ok, limit + 1 < maxLimit
                    ? L("Dynamic Boost פעיל: הגבול זז לפי העומס על המעבד והכרטיס.", "Dynamic Boost is on: the limit moves with the CPU and GPU load.") : null));
        }

        if (N(11) is { } clock) checks.Add(new(L("מהירות ליבה מקסימלית", "Max core clock"), $"{clock:0} MHz", Info));

        return new Section("gpu", L("כרטיס מסך", "Graphics"), "gpu", checks);
    }

    /// <summary>The Rocket League profile in the NVIDIA driver: the two settings that matter for input lag and steady clocks.</summary>
    private static void AddProfileCheck(List<Check> checks)
    {
        Nvidia.Snapshot? snap;
        try { snap = Nvidia.Read(); }
        catch (Exception ex)
        {
            checks.Add(new(L("פרופיל NVIDIA לרוקט ליג", "NVIDIA profile for Rocket League"), L("לא הצלחתי לקרוא", "Couldn't read it"), Info, ex.Message));
            return;
        }
        if (snap is null) return;

        var values = string.Join(" · ", snap.Values.Select(x =>
            (x.Id == Nvidia.PowerManagementId ? L("ניהול חשמל: ", "Power: ") : L("השהיה נמוכה: ", "Low latency: ")) + Nvidia.Describe(x, English)));
        var title = L("פרופיל NVIDIA לרוקט ליג", "NVIDIA profile for Rocket League");
        checks.Add(Nvidia.IsRecommended(snap)
            ? new(title, values, Ok, L("ביצועים מקסימליים ו-Low Latency פעילים למשחק.", "Maximum performance and Low Latency are on for the game."), Fixes.Ref("nvidia-profile"))
            : new(title, values, Warn,
                L("שני דברים בדרייבר עוזרים לרוקט ליג: Prefer maximum performance מחזיק את הכרטיס במהירות מלאה בלי ירידות באמצע משחק, ו-Low Latency Mode מקצר את התור של הפריימים, וכך הלחיצה מגיעה למסך מהר יותר. זה רק פרופיל בדרייבר, כמו בלוח הבקרה של NVIDIA, ולא נוגע במשחק.",
                  "Two driver settings help Rocket League: Prefer maximum performance keeps the GPU at full clocks with no dips mid-match, and Low Latency Mode shortens the frame queue so your input reaches the screen sooner. It's only a driver profile, the same as the NVIDIA Control Panel, and doesn't touch the game."),
                Fixes.Ref("nvidia-profile")));
    }

    /// <summary>
    /// Rocket League's frame cap in the driver. Frames beyond what the screen shows are heat for nothing, and on a
    /// laptop that runs into its heat limit that heat costs clock speed.
    /// </summary>
    private static void AddFrameCapCheck(List<Check> checks)
    {
        uint cap;
        bool gsync;
        try { cap = Nvidia.ReadFrameCap(); gsync = Nvidia.GsyncOn(); }
        catch { return; }
        var hz = Fixes.MainRefreshHz();
        var recommended = Nvidia.RecommendedFrameCap(hz, gsync);
        var title = L("תקרת FPS לרוקט ליג (NVIDIA)", "Rocket League FPS cap (NVIDIA)");
        checks.Add(cap == 0
            ? new(title, L("ללא תקרה", "No cap"), Warn,
                L($"המסך מציג {hz} פריימים בשנייה. כל פריים מעבר לזה רק מחמם את הכרטיס, ובלפטופ שמגיע לגבול החום זה עולה במהירות. התיקון קובע תקרה של {recommended} FPS בפרופיל של המשחק בדרייבר{(gsync ? " (3 מתחת לקצב המסך, כי G-SYNC פעיל: ההשהיה הכי נמוכה)" : "")}.",
                  $"The screen shows {hz} frames a second. Every frame beyond that only heats the card, and on a laptop at its heat limit that costs clock speed. The fix sets a {recommended} FPS cap in the game's driver profile{(gsync ? " (3 below the refresh rate because G-SYNC is on: the lowest delay)" : "")}."),
                Fixes.Ref("nvidia-fps-cap"))
            : new(title, $"{cap} FPS", Ok, null, Fixes.Ref("nvidia-fps-cap")));
    }

    /// <summary>
    /// The global NVIDIA profile applies to every app without its own profile, the Windows desktop included.
    /// "Prefer maximum performance" there keeps the card at full clocks all day: heat with nothing to show for it.
    /// </summary>
    private static void AddRestingCheck(List<Check> checks, string pstate, double? util, double? watts, double? temp)
    {
        Nvidia.SettingValue? global;
        try { global = Nvidia.ReadGlobalPower(); }
        catch { return; }
        if (global is null) return;

        var awake = pstate == "P0" && util is < 15;
        var now = string.Join(" · ", new[] { pstate, watts is { } w ? $"{w:0} W" : null, temp is { } t ? $"{t:0}°C" : null }.Where(s => s is not null && s != ""));
        var title = L("כרטיס המסך במנוחה", "GPU at rest");
        if (global.Value == Nvidia.PreferMaxPerformance)
            checks.Add(new(title, $"{L("לא נח", "Never rests")} · {now}", Warn,
                L("בהגדרה הגלובלית של NVIDIA מוגדר Prefer maximum performance, ולכן הכרטיס רץ במהירות מלאה גם בשולחן העבודה. בלפטופ זה חום מיותר שמגיע למשחק כשהמחשב כבר חם. התיקון מחזיר רק את ההגדרה הגלובלית לברירת המחדל; הפרופיל של רוקט ליג נשאר על ביצועים מקסימליים.",
                  "NVIDIA's global profile is set to Prefer maximum performance, so the card runs at full clocks even on the desktop. On a laptop that is wasted heat, and the match starts on a hot machine. The fix resets only the global setting to the driver default; Rocket League's own profile stays at maximum performance."),
                Fixes.Ref("nvidia-global-power")));
        else if (awake)
            checks.Add(new(title, $"{L("ער", "Awake")} · {now}", Info,
                L("הכרטיס לא ירד למצב מנוחה בזמן הסריקה. לפעמים תוכנה פתוחה או מסך בקצב רענון גבוה מחזיקים אותו ער.",
                  "The card didn't drop to its resting state during the scan. An open app or a high-refresh display sometimes keeps it awake."),
                Fixes.Ref("nvidia-global-power")));
        else
            checks.Add(new(title, $"{L("נח", "Resting")} · {now}", Ok, null, Fixes.Ref("nvidia-global-power")));
    }

    /// <summary>The card's power limit now, its base and its ceiling with Dynamic Boost (W), or nulls without an NVIDIA card.</summary>
    internal static (double? Enforced, double? Base, double? Max) PowerLimits()
    {
        var smi = FindNvidiaSmi();
        if (smi is null) return (null, null, null);
        (double? Enforced, double? Base, double? Max) Read()
        {
            var v = Shell.Run(smi, "--query-gpu=enforced.power.limit,power.default_limit,power.max_limit --format=csv,noheader,nounits")
                ?.Split('\n')[0].Split(',').Select(s => double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var w) ? w : (double?)null).ToArray();
            return v is { Length: 3 } ? (v[0], v[1], v[2]) : (null, null, null);
        }
        var first = Read();
        // Dynamic Boost shifts power to a busy CPU for a moment; only a limit that stays at the base means a quiet mode.
        if (PowerCheck.GpuBelowFullPower(first.Enforced, first.Base, first.Max) != true) return first;
        Thread.Sleep(600);
        var second = Read();
        return second.Enforced > first.Enforced ? second : first;
    }

    /// <summary>The card's top graphics clock in MHz, or null without an NVIDIA card.</summary>
    internal static double? MaxClock()
    {
        var smi = FindNvidiaSmi();
        var line = smi is null ? null : Shell.Run(smi, "--query-gpu=clocks.max.graphics --format=csv,noheader,nounits")?.Split('\n')[0].Trim();
        return double.TryParse(line, NumberStyles.Float, CultureInfo.InvariantCulture, out var mhz) && mhz > 0 ? mhz : null;
    }

    internal static string? FindNvidiaSmi()
    {
        string[] candidates =
        [
            Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe"),
            @"C:\Program Files\NVIDIA Corporation\NVSMI\nvidia-smi.exe",
        ];
        return candidates.FirstOrDefault(File.Exists);
    }
}
