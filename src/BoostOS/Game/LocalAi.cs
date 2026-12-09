using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using BoostOS.Core;
using BoostOS.Diagnostics;

namespace BoostOS.Game;

/// <summary>
/// Local AI models (llama.cpp's server, Ollama) hold gigabytes of graphics memory and RAM while loaded. At the start
/// of a game, Ollama is asked to unload its models (it loads them again by itself on the next question); a server
/// that steps aside by itself (an assistant with its own game mode) is only checked and reported. No process is
/// ever closed.
/// </summary>
internal static class LocalAi
{
    public sealed record Server(int Pid, string Label);

    private const string Ollama = "http://127.0.0.1:11434";

    /// <summary>AI servers that look loaded on the graphics card right now (CPU-only servers are left out).</summary>
    public static List<Server> OnCard()
    {
        var list = new List<Server>();
        foreach (var row in Wmi.Query("SELECT ProcessId, Name, CommandLine FROM Win32_Process WHERE Name = 'llama-server.exe' OR Name = 'ollama.exe' OR Name = 'ollama_llama_server.exe'"))
        {
            var name = (row.Str("Name") ?? "").ToLowerInvariant();
            var cmd = row.Str("CommandLine") ?? "";
            if (!OnCard(name, cmd)) continue;
            if (int.TryParse(row.Str("ProcessId"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid))
                list.Add(new(pid, Label(name, cmd)));
        }
        return list;
    }

    /// <summary>Whether a server's command line means a model on the graphics card.</summary>
    internal static bool OnCard(string name, string cmd)
    {
        var args = $" {cmd} ";
        return name switch
        {
            "llama-server.exe" => !args.Contains(" --embedding", StringComparison.OrdinalIgnoreCase)
                                  && !args.Contains(" -ngl 0 ") && !args.Contains(" --n-gpu-layers 0 ") && !args.Contains(" --gpu-layers 0 "),
            "ollama.exe" => args.Contains(" runner ", StringComparison.OrdinalIgnoreCase),
            "ollama_llama_server.exe" => true,
            _ => false,
        };
    }

    /// <summary>"llama-server (gemma-4-26B-A4B)" from the model file on the command line.</summary>
    internal static string Label(string name, string cmd)
    {
        var app = name.StartsWith("ollama", StringComparison.Ordinal) ? "Ollama" : "llama-server";
        var parts = cmd.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var at = Array.FindIndex(parts, p => p is "-m" or "--model");
        if (at < 0 || at + 1 >= parts.Length) return app;
        var model = Path.GetFileNameWithoutExtension(parts[at + 1].Trim('"'));
        var cut = model.IndexOf("-it", StringComparison.OrdinalIgnoreCase);
        if (cut > 0) model = model[..cut];
        return $"{app} ({(model.Length > 28 ? model[..28] : model)})";
    }

    /// <summary>Asks a running Ollama to unload every loaded model now. Returns the models it was asked to unload.</summary>
    public static List<string> UnloadOllama()
    {
        var done = new List<string>();
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            var ps = JsonNode.Parse(http.GetStringAsync($"{Ollama}/api/ps").GetAwaiter().GetResult());
            foreach (var m in ps?["models"]?.AsArray() ?? [])
            {
                var model = m?["model"]?.GetValue<string>() ?? m?["name"]?.GetValue<string>();
                if (string.IsNullOrEmpty(model)) continue;
                using var answer = http.PostAsJsonAsync($"{Ollama}/api/generate", new { model, keep_alive = 0 }).GetAwaiter().GetResult();
                if (answer.IsSuccessStatusCode) done.Add(model);
            }
        }
        catch { /* no Ollama here, or it didn't answer: nothing to do */ }
        return done;
    }

    /// <summary>Graphics memory in use on the NVIDIA card, in MB.</summary>
    public static double? VramUsedMb()
    {
        var smi = GpuCheck.FindNvidiaSmi();
        var line = smi is null ? null : Shell.Run(smi, "--query-gpu=memory.used --format=csv,noheader,nounits", 5000)?.Split('\n')[0].Trim();
        return double.TryParse(line, NumberStyles.Float, CultureInfo.InvariantCulture, out var mb) ? mb : null;
    }

    /// <summary>RAM in use, in GB.</summary>
    public static double? RamUsedGb() => MemoryProbe.Read() is { } m ? m.UsedPct / 100 * m.TotalGb : null;
}
