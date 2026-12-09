using System.Diagnostics;
using System.Text.Json;
using BoostOS.Core;
using BoostOS.Diagnostics;
using static BoostOS.Core.I18n;

namespace BoostOS.Game;

public sealed record PlanItem(string Title, string Detail, bool WillRun);

public sealed record StepResult(string Title, string Detail, string Result); // done | skipped | failed | notice (only the player can change it)

public sealed record GameModeStatus(bool Active, DateTime? Since, IReadOnlyList<PlanItem> Plan, IReadOnlyList<StepResult> Steps);

/// <summary>
/// Game Mode: get the PC out of the game's way, remember exactly what was changed, and put it back afterwards.
/// The snapshot lives on disk, so even if BoostOS is closed or crashes, the next start can still restore.
/// Nothing here touches the Rocket League process.
/// </summary>
internal static class GameMode
{
    private static readonly object StateGate = new();
    private sealed record AppRule(string Label, string[] Processes, string? CloseArgs, string? RelaunchArgs);

    // Apps that only get in the way during a match: background sync, updaters and phone/desktop extras that can
    // grab the network or CPU mid-game. Browsers, Discord, Spotify, the Epic launcher, controller and keyboard
    // software, and Claude are deliberately left alone.
    private static readonly AppRule[] Rules =
    [
        new("OneDrive", ["OneDrive"], "/shutdown", "/background"),
        new("Steam", ["steam"], "-shutdown", "-silent"),
        new("Phone Link", ["PhoneExperienceHost", "CrossDeviceService", "CrossDeviceResume"], null, null),
        new("Widgets", ["Widgets"], null, null), // WidgetService is respawned by Windows at once, so leave it
        new("Teams", ["ms-teams"], null, null),
        new("Copilot", ["Copilot"], null, null),
        new("Adobe Creative Cloud", ["Creative Cloud", "Adobe Desktop Service", "CCXProcess", "AdobeIPCBroker"], null, null),
        // Seen in recorded sessions: tray apps that keep polling during a match. DualSense Edge profiles live on the
        // controller itself, so its companion app isn't needed to play; Intel's panel comes back silently afterwards.
        new("PlayStation Accessories", ["PlayStationAccessories"], null, null),
        new("Intel Graphics Software", ["IntelGraphicsSoftware"], null, "-s"),
    ];

    public sealed class Snapshot
    {
        public DateTime Since { get; set; }
        public List<Relaunch> Relaunch { get; set; } = [];
        public Guid? Overlay { get; set; }
        public string? WifiScanStoppedOn { get; set; }
        public List<StepResult> Steps { get; set; } = [];
        /// <summary>Background processes put into efficiency mode, with the priority each one had.</summary>
        public List<BackgroundThrottle.Throttled> Throttled { get; set; } = [];
        /// <summary>Local AI servers on the graphics card when the game started, checked again a minute in.</summary>
        public AiAtStart? Ai { get; set; }
    }

    public sealed record AiAtStart(List<int> Pids, List<string> Labels, double? VramMb, double? RamGb, DateTime At)
    {
        public bool Checked { get; init; }
    }

    private static readonly Dictionary<string, string> AppNames = new()
    {
        ["chrome"] = "Chrome", ["msedge"] = "Edge", ["firefox"] = "Firefox", ["brave"] = "Brave", ["opera"] = "Opera", ["opera_gx"] = "Opera GX",
        ["chatgpt"] = "ChatGPT", ["claude"] = "Claude", ["codex"] = "Codex", ["node"] = "Node.js", ["java"] = "Java", ["javaw"] = "Java",
        ["qemu-system-x86_64"] = "QEMU", ["qemu-system-x86_64-headless"] = "Android emulator", ["code"] = "VS Code", ["cursor"] = "Cursor",
        ["studio64"] = "Android Studio", ["githubdesktop"] = "GitHub Desktop", ["whatsapp"] = "WhatsApp", ["whatsapp.root"] = "WhatsApp",
        ["telegram"] = "Telegram", ["slack"] = "Slack", ["ms-teams"] = "Teams", ["teams"] = "Teams", ["zoom"] = "Zoom",
        ["epicwebhelper"] = "Epic Games Launcher", ["winword"] = "Word", ["excel"] = "Excel", ["outlook"] = "Outlook", ["olk"] = "Outlook",
    };

    private static string AppList(IEnumerable<string> processNames)
    {
        var names = processNames.Select(n => AppNames.GetValueOrDefault(n, n)).Distinct().ToList();
        return string.Join(", ", names.Take(6)) + (names.Count > 6 ? L($" ועוד {names.Count - 6}", $" and {names.Count - 6} more") : "");
    }

    private static List<string> RunningTargets(IReadOnlySet<string> game) =>
        ProcessInfo.Snapshot().Where(e => BackgroundThrottle.IsTarget(e.Name, game)).Select(e => e.Name).Distinct().ToList();

    public sealed record Relaunch(string Label, string Exe, string Args);

    private static string StatePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BoostOS", "gamemode.json");

    public static bool IsActive
    {
        get { lock (StateGate) return File.Exists(StatePath); }
    }

    /// <param name="periodicWifiSpikes">From the last network test: true = spikes on a fixed beat were found, null = no test yet.</param>
    public static GameModeStatus Status(bool? periodicWifiSpikes, string? store = null)
    {
        lock (StateGate)
        {
            var snap = Load();
            var active = IsActive;
            IReadOnlyList<StepResult> steps = snap?.Steps ?? [];
            if (active && snap is null)
                steps = [new(L("שחזור מצב משחק", "Game Mode recovery"),
                    L("קובץ השחזור לא קריא. הוא נשמר ולא יוחלף, כדי לא לאבד את ההגדרות המקוריות.",
                      "The recovery file cannot be read. It has been kept to preserve the original settings."), "failed")];
            return new GameModeStatus(active, snap?.Since, BuildPlan(periodicWifiSpikes, store), steps);
        }
    }

    private static List<PlanItem> BuildPlan(bool? periodicWifiSpikes, string? store)
    {
        var plan = new List<PlanItem>();

        var running = RunningRules(store).Select(r => r.Label).ToList();
        plan.Add(running.Count > 0
            ? new(L("סגירת תוכנות רקע", "Close background apps"),
                L($"{string.Join(", ", running)}. הן מסנכרנות, מעדכנות ושולחות התראות באמצע משחק.",
                  $"{string.Join(", ", running)}. They sync, update and pop notifications mid-match."), true)
            : new(L("סגירת תוכנות רקע", "Close background apps"), L("אין כרגע מה לסגור.", "Nothing to close right now."), false));

        var heavy = RunningTargets(new HashSet<string>());
        if (heavy.Count > 0)
            plan.Add(new(L("Efficiency mode לתוכנות כבדות", "Efficiency mode for heavy apps"),
                L($"{AppList(heavy)}: ממשיכות לרוץ, אבל בעדיפות הכי נמוכה במעבד, כמו העלה ב-Task Manager.",
                  $"{AppList(heavy)}: they keep running, but at the lowest CPU priority, like the leaf in Task Manager."), true));

        if (Tuning.PowerPlan.IsActive)
            plan.Add(new(L("חשמל", "Power"), L("תוכנית BoostOS כבר פעילה: ביצועים מלאים במטען.", "The BoostOS plan is already on: full performance on the charger."), true));
        else if (PowerCheck.ActiveScheme() == PowerCheck.Balanced)
            plan.Add(PowerCheck.Overlay() == PowerCheck.OverlayBestPerformance
                ? new(L("מצב חשמל Best performance", "Best performance power mode"), L("כבר מוגדר.", "Already set."), false)
                : new(L("מצב חשמל Best performance", "Best performance power mode"),
                    L("המעבד לא יוריד מהירות באמצע משחק. חוזר למצב הקודם בסוף.", "The CPU won't clock down mid-match. Goes back afterwards."), true));

        plan.Add(new(L("שקט לאורך כל המשחק", "Quiet for the whole game"),
            L("כל דקה: תוכנות שנפתחו בינתיים, וכל תוכנה שעובדת קשה ברקע (2% מהמעבד ומעלה), עוברות ל-Efficiency mode. לא נוגעים בסאונד, שיחות, הקלטה, שלטים ובווינדוס עצמו.",
              "Every minute: apps opened meanwhile, and any app working hard in the background (2% of the CPU or more), go into efficiency mode. Sound, voice chat, recording, controllers and Windows itself are never touched."), true));
        plan.Add(new(L("תוכנה כבדה מוגבלת לליבה אחת", "A heavy app held to one core"),
            L($"Efficiency mode לא עוצר תוכנה כשיש ליבות פנויות. תוכנה שלוקחת {BackgroundThrottle.TameShare:0}% מהמעבד ומעלה שתי דקות ברצף (אמולטור, קומפילציה) מוגבלת לליבה האחרונה: ממשיכה לרוץ, לאט יותר, ומשאירה למשחק ולכרטיס חום והספק. חוזרת בסוף.",
              $"Efficiency mode doesn't stop an app while cores are free. One that takes {BackgroundThrottle.TameShare:0}% of the CPU or more for two minutes straight (an emulator, a build) is held to the last core: it keeps running, slower, and leaves heat and power to the game and the GPU. Back afterwards."), true));
        if (Safe(LocalAi.OnCard) is { Count: > 0 } ai)
            plan.Add(new(L("AI מקומי", "Local AI"),
                L($"{string.Join(", ", ai.Select(a => a.Label))} על כרטיס המסך. Ollama מתבקש לפנות את הזיכרון (ייטען שוב כשתשאל); עוזר עם מצב משחק משלו יורד לבד, ו-BoostOS בודק אחרי דקה שזה קרה.",
                  $"{string.Join(", ", ai.Select(a => a.Label))} on the graphics card. Ollama is asked to free its memory (it loads again when you ask); an assistant with its own game mode steps aside by itself, and BoostOS checks a minute in that it did."), true));

        if (LaptopHeldDown() is { } held)
            plan.Add(new(L("מצב הלפטופ", "Laptop mode"), held, true));

        plan.Add(periodicWifiSpikes switch
        {
            true => new(L("סריקת Wi-Fi ברקע", "Wi-Fi background scans"),
                L("נמצאו קפיצות בקצב קבוע, אך זו אינה הוכחה לסריקות Wi-Fi. הגדרות החיבור נשארות כפי שהן.",
                  "Periodic spikes were found, but they do not prove Wi-Fi scanning is the cause. Connection settings stay as they are."), false),
            false => new(L("סריקת Wi-Fi ברקע", "Wi-Fi background scans"),
                L("לא נוגעים: בבדיקת הרשת לא נמצאו קפיצות קבועות.", "Left alone: the network test found no spikes on a fixed beat."), false),
            null => new(L("סריקת Wi-Fi ברקע", "Wi-Fi background scans"),
                L("לא נוגעים: עוד לא הורצה בדיקת רשת.", "Left alone: no network test has been run yet."), false),
        });

        plan.Add(new(L("אחרי המשחק", "After the match"),
            L("כשהמשחק נסגר הכל חוזר לבד: Steam ו-OneDrive נפתחים שוב ומצב החשמל חוזר.",
              "When the game closes, everything goes back by itself: Steam and OneDrive reopen and the power mode is restored."), true));
        return plan;
    }

    /// <param name="store">The store of the game about to start: its launcher must stay open.</param>
    /// <param name="gameProcesses">The game's own process names, never throttled.</param>
    public static GameModeStatus Apply(bool? periodicWifiSpikes, string? store = null, IEnumerable<string>? gameProcesses = null)
    {
        lock (StateGate) return ApplyCore(periodicWifiSpikes, store, gameProcesses ?? []);
    }

    /// <summary>
    /// While a game runs: apps opened since Game Mode started (a new browser tab is a new process) go into
    /// efficiency mode too. Cheap, and called about once a minute.
    /// </summary>
    public static void KeepQuiet(IEnumerable<string> gameProcesses)
    {
        lock (StateGate)
        {
            var snap = Load();
            if (snap is null) return;
            var game = gameProcesses.ToList();
            var before = JsonSerializer.Serialize(snap.Throttled);
            var added = BackgroundThrottle.Apply(game, snap.Throttled);
            snap.Throttled.AddRange(added);
            // Then whatever was measured working hard in the background since the last look, known or not.
            var loads = BackgroundThrottle.Measure();
            var busy = loads is null ? [] : BackgroundThrottle.ApplyBusy(game, snap.Throttled, loads: loads);
            snap.Throttled.AddRange(busy);
            if (busy.Count > 0)
            {
                snap.Steps.Add(new(L("תוכנה עמוסה ברקע", "Busy background app"),
                    L($"{AppList(busy.Select(t => t.Name))} עבדה קשה בזמן המשחק ועברה ל-Efficiency mode", $"{AppList(busy.Select(t => t.Name))} worked hard during the game and went into efficiency mode"), "done"));
                Log.Write($"Game Mode quieted busy apps: {string.Join(", ", busy.Select(t => t.Name).Distinct())}");
            }
            // An app efficiency mode didn't slow down, still taking a core or more: held to one core.
            var tamed = loads is null ? [] : BackgroundThrottle.Tame(game, snap.Throttled, loads);
            foreach (var t in tamed)
            {
                snap.Steps.Add(new(L("תוכנה כבדה", "Heavy app"),
                    L($"{AppList([t.Name])} לקחה {t.TamedFrom:0}% מהמעבד גם ב-Efficiency mode, והוגבלה לליבה אחת עד סוף המשחק",
                      $"{AppList([t.Name])} took {t.TamedFrom:0}% of the CPU even in efficiency mode, and was held to one core until the game ends"), "done"));
                Log.Write($"Game Mode held {t.Name} ({t.TamedFrom:0.#}% CPU) to one core");
            }
            CheckAi(snap);
            if (JsonSerializer.Serialize(snap.Throttled) != before || added.Count > 0 || busy.Count > 0 || tamed.Count > 0 || snap.Ai is { Checked: true }) Save(snap);
        }
    }

    private static T? Safe<T>(Func<T> read) where T : class
    {
        try { return read(); } catch { return null; }
    }

    /// <summary>A minute into the game: did the local AI step off the card? Said once, with what it freed.</summary>
    private static void CheckAi(Snapshot snap)
    {
        if (snap.Ai is not { Checked: false } ai || DateTime.Now - ai.At < TimeSpan.FromSeconds(45)) return;
        var still = (Safe(LocalAi.OnCard) ?? []).Where(s => ai.Pids.Contains(s.Pid)).ToList();
        var vram = ai.VramMb - LocalAi.VramUsedMb();
        var ram = ai.RamGb - LocalAi.RamUsedGb();
        snap.Ai = ai with { Checked = true };
        if (still.Count > 0)
        {
            snap.Steps.Add(new(L("AI מקומי", "Local AI"),
                L($"{string.Join(", ", still.Select(s => s.Label))} עדיין על כרטיס המסך באמצע המשחק ותופס ממנו זיכרון. BoostOS לא סוגר אותו; אם הוא לא נחוץ בזמן משחק, כדאי לפרוק אותו.",
                  $"{string.Join(", ", still.Select(s => s.Label))} is still on the graphics card mid-game, holding its memory. BoostOS doesn't close it; if you don't need it while playing, unload it."), "notice"));
            Log.Write($"Game Mode: local AI still on the card: {string.Join(", ", still.Select(s => s.Label))}");
            return;
        }
        var freed = new List<string>();
        if (vram >= 300) freed.Add(L($"{vram / 1024:0.#}GB מזיכרון הכרטיס", $"{vram / 1024:0.#} GB of graphics memory"));
        if (ram >= 0.5) freed.Add(L($"{ram:0.#}GB RAM", $"{ram:0.#} GB of RAM"));
        snap.Steps.Add(new(L("AI מקומי", "Local AI"),
            freed.Count > 0
                ? L($"{string.Join(", ", ai.Labels)} ירד מהכרטיס כשהמשחק התחיל ופינה {string.Join(" ו-", freed)}", $"{string.Join(", ", ai.Labels)} stepped off the card when the game started and freed {string.Join(" and ", freed)}")
                : L($"{string.Join(", ", ai.Labels)} ירד מהכרטיס כשהמשחק התחיל", $"{string.Join(", ", ai.Labels)} stepped off the card when the game started"), "done"));
        Log.Write($"Game Mode: local AI stepped aside ({string.Join(", ", ai.Labels)}), freed VRAM {vram:0} MB, RAM {ram:0.0} GB");
    }

    private static GameModeStatus ApplyCore(bool? periodicWifiSpikes, string? store, IEnumerable<string> gameProcesses)
    {
        if (IsActive) return Status(periodicWifiSpikes, store);

        var snap = new Snapshot { Since = DateTime.Now };
        Save(snap); // first, so a crash half-way can still be restored

        foreach (var rule in RunningRules(store))
        {
            try
            {
                var relaunch = Close(rule, pending =>
                {
                    snap.Relaunch.Add(pending);
                    Save(snap); // remember how to reopen the app before closing it
                });
                snap.Steps.Add(new(rule.Label, relaunch is null ? L("נסגר", "Closed") : L("נסגר, ייפתח שוב בסוף", "Closed, reopens afterwards"), "done"));
            }
            catch (Exception ex)
            {
                snap.Steps.Add(new(rule.Label, L($"לא הצלחתי לסגור: {ex.Message}", $"Could not close: {ex.Message}"), "failed"));
            }
            Save(snap);
        }

        try
        {
            var throttled = BackgroundThrottle.Apply(gameProcesses, []);
            snap.Throttled.AddRange(throttled);
            if (throttled.Count > 0)
                snap.Steps.Add(new(L("Efficiency mode", "Efficiency mode"),
                    L($"{throttled.Count} תהליכים ברקע ירדו לעדיפות הכי נמוכה: {AppList(throttled.Select(t => t.Name))}",
                      $"{throttled.Count} background processes dropped to the lowest priority: {AppList(throttled.Select(t => t.Name))}"), "done"));
        }
        catch (Exception ex)
        {
            snap.Steps.Add(new(L("Efficiency mode", "Efficiency mode"), ex.Message, "failed"));
        }
        Save(snap);

        if (Tuning.PowerPlan.IsActive)
            snap.Steps.Add(new(L("חשמל", "Power"), L("תוכנית BoostOS: ביצועים מלאים", "BoostOS plan: full performance"), "done"));
        else if (PowerCheck.ActiveScheme() == PowerCheck.Balanced && PowerCheck.Overlay() is { } overlay)
        {
            if (overlay == PowerCheck.OverlayBestPerformance)
                snap.Steps.Add(new(L("מצב חשמל", "Power mode"), L("כבר על Best performance", "Already on Best performance"), "skipped"));
            else
            {
                snap.Overlay = overlay;
                Save(snap); // persist the original mode before changing Windows
                snap.Steps.Add(Native.PowerSetActiveOverlayScheme(PowerCheck.OverlayBestPerformance) == 0
                    ? new(L("מצב חשמל", "Power mode"), L("עבר ל-Best performance", "Switched to Best performance"), "done")
                    : new(L("מצב חשמל", "Power mode"), L("ווינדוס לא אישר את השינוי", "Windows refused the change"), "failed"));
            }
        }

        // What only the laptop and the driver decide: say it now, before the match, when it can still be changed.
        if (LaptopHeldDown() is { } held)
            snap.Steps.Add(new(L("מצב הלפטופ", "Laptop mode"), held, "notice"));
        var forRocketLeague = !gameProcesses.Any() || gameProcesses.Contains("rocketleague");
        if (forRocketLeague && DriverProfileLost() is { } lost)
            snap.Steps.Add(new(L("פרופיל NVIDIA", "NVIDIA profile"), lost, "notice"));

        // Local AI: Ollama is asked to unload; whatever is on the card now is checked again a minute in.
        try
        {
            var unloaded = LocalAi.UnloadOllama();
            if (unloaded.Count > 0)
                snap.Steps.Add(new(L("AI מקומי", "Local AI"),
                    L($"Ollama פינה את {string.Join(", ", unloaded)} מהזיכרון. ייטען שוב לבד כשתשאל אותו משהו.", $"Ollama unloaded {string.Join(", ", unloaded)}. It loads again by itself when you ask it something."), "done"));
            var onCard = LocalAi.OnCard();
            if (onCard.Count > 0)
                snap.Ai = new AiAtStart([.. onCard.Select(s => s.Pid)], [.. onCard.Select(s => s.Label)], LocalAi.VramUsedMb(), LocalAi.RamUsedGb(), DateTime.Now);
        }
        catch { /* best effort: never block the game */ }

        try { BackgroundThrottle.ResetStreaks(); BackgroundThrottle.Mark(); } catch { } // the starting line for measuring busy apps during the game
        Save(snap);
        return Status(periodicWifiSpikes);
    }

    private static (string? Text, long At)? laptopCache;

    /// <summary>
    /// The GPU held to its base power instead of its Dynamic Boost ceiling: what Control Center's quieter modes do.
    /// Null when the card has its full power (or this isn't an NVIDIA laptop). Read at most every half minute.
    /// </summary>
    private static string? LaptopHeldDown()
    {
        if (laptopCache is { } c && Environment.TickCount64 - c.At < 30_000) return c.Text;
        string? text = null;
        try
        {
            var (enforced, basePower, max) = GpuCheck.PowerLimits();
            if (PowerCheck.GpuBelowFullPower(enforced, basePower, max) == true)
                text = L($"הכרטיס מוגבל ל-{enforced:0}W מתוך {max:0}W: הלפטופ לא במצב Performance. ב-Control Center בחר Performance לפני שהמשחק מתחיל.",
                    $"The GPU is held to {enforced:0} of {max:0} W: the laptop isn't in Performance mode. Choose Performance in Control Center before the game starts.");
        }
        catch { }
        laptopCache = (text, Environment.TickCount64);
        return text;
    }

    /// <summary>Rocket League's driver profile lost what BoostOS set (a driver update resets it), or null when it's fine.</summary>
    private static string? DriverProfileLost()
    {
        try
        {
            var profile = Tuning.Nvidia.Read();
            var capLost = Tuning.Fixes.Applied().Any(f => f.Id == "nvidia-fps-cap") && Tuning.Nvidia.ReadFrameCap() == 0;
            if (profile is not null && Tuning.Nvidia.IsRecommended(profile) && !capLost) return null;
            if (profile is null && !capLost) return null;
            return L("ההגדרות של רוקט ליג בדרייבר אבדו (קורה אחרי עדכון דרייבר). באבחון → תיקונים אפשר להחזיר אותן בלחיצה.",
                "Rocket League's driver settings were lost (it happens after a driver update). Diagnostics → Fixes puts them back in one press.");
        }
        catch { return null; }
    }

    /// <summary>Apps held to one core this session, with their CPU share before and after, for the session's report.</summary>
    public static List<TamedApp> TamedApps()
    {
        lock (StateGate)
            return Load()?.Throttled.Where(t => t.OldAffinity is not null)
                .Select(t => new TamedApp(t.Name, t.TamedFrom ?? 0, t.TamedTo)).ToList() ?? [];
    }

    /// <summary>What Game Mode did this session, for the session's report. Read before Restore clears it.</summary>
    public static List<string> Actions()
    {
        lock (StateGate)
        {
            var snap = Load();
            if (snap is null) return [];
            var list = new List<string>();
            var closed = snap.Steps.Where(s => s.Result == "done" && Rules.Any(r => r.Label == s.Title)).Select(s => s.Title).Distinct().ToList();
            if (closed.Count > 0) list.Add(L($"סגר את {string.Join(", ", closed)}", $"closed {string.Join(", ", closed)}"));
            var known = snap.Throttled.Where(t => !t.Busy).Select(t => t.Name).ToList();
            if (known.Count > 0) list.Add(L($"הוריד לעדיפות נמוכה את {AppList(known)}", $"lowered {AppList(known)}"));
            var busy = snap.Throttled.Where(t => t.Busy && t.OldAffinity is null).Select(t => t.Name).ToList();
            if (busy.Count > 0) list.Add(L($"השתיק כשעבדו קשה: {AppList(busy)}", $"quieted when they worked hard: {AppList(busy)}"));
            foreach (var t in snap.Throttled.Where(t => t.OldAffinity is not null))
                list.Add(t.TamedTo is { } after
                    ? L($"הגביל לליבה אחת את {AppList([t.Name])}: {t.TamedFrom:0}% מהמעבד ← {after:0}%", $"held {AppList([t.Name])} to one core: {t.TamedFrom:0}% of the CPU → {after:0}%")
                    : L($"הגביל לליבה אחת את {AppList([t.Name])} ({t.TamedFrom:0}% מהמעבד)", $"held {AppList([t.Name])} to one core ({t.TamedFrom:0}% of the CPU)"));
            list.AddRange(snap.Steps.Where(s => s.Title == L("AI מקומי", "Local AI") && s.Result == "done").Select(s => s.Detail));
            list.AddRange(snap.Steps.Where(s => s.Result == "notice").Select(s => $"{s.Title}: {s.Detail}"));
            return list;
        }
    }

    public static GameModeStatus Restore(bool? periodicWifiSpikes)
    {
        lock (StateGate)
        {
            var snap = Load();
            if (snap is null) return Status(periodicWifiSpikes);

            var pending = RestorePending(snap,
                r =>
                {
                    using var process = Process.Start(new ProcessStartInfo(r.Exe, r.Args)
                    { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(r.Exe) ?? "" });
                    if (process is null) throw new InvalidOperationException(L("התוכנה לא נפתחה", "The app did not start"));
                },
                overlay => Native.PowerSetActiveOverlayScheme(overlay) == 0,
                nic => Shell.Run("netsh", $"wlan set autoconfig enabled=yes interface=\"{nic}\"") is not null);

            // Best effort: processes that exited meanwhile need nothing back.
            if (snap.Throttled.Count > 0)
            {
                try { BackgroundThrottle.Restore(snap.Throttled); } catch { }
                snap.Steps.Add(new(L("Efficiency mode", "Efficiency mode"),
                    L($"{snap.Throttled.Count} תהליכים חזרו לעדיפות הרגילה", $"{snap.Throttled.Count} processes back to their usual priority"), "done"));
                snap.Throttled.Clear();
            }

            if (pending) Save(snap);
            else File.Delete(StatePath);
            return Status(periodicWifiSpikes);
        }
    }

    /// <summary>Attempt every independent recovery item; leave failed items available for another try.</summary>
    internal static bool RestorePending(Snapshot snap, Action<Relaunch> relaunch, Func<Guid, bool> restorePower, Func<string, bool> restoreWifi)
    {
        snap.Steps.Clear();
        void Attempt(string title, Action restore)
        {
            try
            {
                restore();
                snap.Steps.Add(new(title, L("הוחזר למצב הקודם", "Restored"), "done"));
            }
            catch (Exception ex)
            {
                snap.Steps.Add(new(title,
                    L($"השחזור נכשל: {ex.Message}. ההגדרות המקוריות נשמרו. אפשר לנסות שוב בלחצן השחזור.",
                      $"Recovery failed: {ex.Message}. The original settings were kept. Use the restore button to retry."), "failed"));
            }
        }

        if (snap.Overlay is { } overlay)
            Attempt(L("מצב חשמל", "Power mode"), () =>
            {
                if (!restorePower(overlay)) throw new InvalidOperationException(L("ווינדוס לא אישר את השינוי", "Windows refused the change"));
                snap.Overlay = null;
            });
        // Old snapshots may contain a paused Wi-Fi service. New sessions never disable it automatically.
        if (snap.WifiScanStoppedOn is { } nic)
            Attempt(L("סריקת Wi-Fi", "Wi-Fi scans"), () =>
            {
                if (!restoreWifi(nic)) throw new InvalidOperationException(L("ווינדוס לא אישר את השינוי; ייתכן שנדרשות הרשאות מנהל", "Windows refused the change; administrator rights may be needed"));
                snap.WifiScanStoppedOn = null;
            });

        foreach (var r in snap.Relaunch.ToArray())
            Attempt(r.Label, () =>
            {
                relaunch(r);
                snap.Relaunch.Remove(r);
            });

        return snap.Overlay is not null || snap.WifiScanStoppedOn is not null || snap.Relaunch.Count > 0;
    }

    public static List<string> RunningLabels() => RunningRules(null).Select(r => r.Label).ToList();

    private static IEnumerable<AppRule> RunningRules(string? store)
    {
        // Never close the launcher of the game that is about to run.
        var rlOnSteam = store == "Steam" || store is null && RocketLeague.Find()?.Store == "Steam";
        foreach (var rule in Rules)
        {
            if (rlOnSteam && rule.Label == "Steam") continue;
            var procs = rule.Processes.SelectMany(Process.GetProcessesByName).ToList();
            var any = procs.Count > 0;
            foreach (var p in procs) p.Dispose();
            if (any) yield return rule;
        }
    }

    /// <summary>Closes an app politely when it has a shutdown switch, otherwise by window, otherwise by force.</summary>
    private static Relaunch? Close(AppRule rule, Action<Relaunch> recordRelaunch)
    {
        var main = Process.GetProcessesByName(rule.Processes[0]);
        var exe = main.Select(ExePath).FirstOrDefault(p => p is not null);
        foreach (var p in main) p.Dispose();
        var relaunch = rule.RelaunchArgs is not null && exe is not null ? new Relaunch(rule.Label, exe, rule.RelaunchArgs) : null;
        if (relaunch is not null) recordRelaunch(relaunch);

        if (rule.CloseArgs is not null && exe is not null)
        {
            Process.Start(new ProcessStartInfo(exe, rule.CloseArgs) { UseShellExecute = false, CreateNoWindow = true })?.Dispose();
            var deadline = DateTime.Now.AddSeconds(10);
            while (DateTime.Now < deadline && AnyRunning(rule)) Thread.Sleep(250);
        }

        foreach (var p in rule.Processes.SelectMany(Process.GetProcessesByName))
        {
            using (p)
            {
                try
                {
                    if (p.MainWindowHandle != IntPtr.Zero && p.CloseMainWindow() && p.WaitForExit(2000)) continue;
                    p.Kill();
                    p.WaitForExit(2000);
                }
                catch
                {
                    // Already gone, or a system-owned helper we are not allowed to stop.
                }
            }
        }

        return relaunch;
    }

    private static bool AnyRunning(AppRule rule)
    {
        var procs = rule.Processes.SelectMany(Process.GetProcessesByName).ToList();
        foreach (var p in procs) p.Dispose();
        return procs.Count > 0;
    }

    private static string? ExePath(Process p)
    {
        try { return p.MainModule?.FileName; }
        catch
        {
            // 32-bit apps such as Steam: ask WMI instead.
            return Wmi.Query($"SELECT ExecutablePath FROM Win32_Process WHERE ProcessId = {p.Id}").FirstOrDefault()?.Str("ExecutablePath") is { Length: > 0 } path ? path : null;
        }
    }

    private static Snapshot? Load()
    {
        try
        {
            var snap = File.Exists(StatePath) ? JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(StatePath)) : null;
            return snap?.Relaunch is not null && snap.Steps is not null ? snap : null;
        }
        catch { return null; }
    }

    private static void Save(Snapshot snap) => SaveSnapshot(snap, StatePath);

    internal static void SaveSnapshot(Snapshot snap, string path)
    {
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, snap, new JsonSerializerOptions { WriteIndented = true });
                file.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
