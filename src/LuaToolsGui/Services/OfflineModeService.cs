using System.IO;
using System.Text;
using Microsoft.Extensions.Logging;

namespace LuaToolsGui.Services;

/// <summary>
/// Per-game offline mode, as a launch-option wrapper: the game runs inside its own network namespace, so
/// it can reach nothing but loopback whatever it or its anti-cheat tries to contact.
/// </summary>
/// <remarks>
/// The wrapper is <c>unshare --user --map-root-user --net -- %command%</c>, set as the app's ordinary Steam
/// launch options — the same field the Steam UI edits, in <c>userdata/&lt;id&gt;/config/localconfig.vdf</c>.
/// <c>%command%</c> is Steam's own substitution for its launch command, so this puts a process boundary in
/// front of the game without touching appinfo, Proton selection, or the game's files: the network namespace
/// is created unprivileged (user namespace + net namespace), needs no root, and disappears with the game.
///
/// Two earlier approaches were tried and rejected on this machine, both because Steam owns the file:
/// a local compatibility tool mapped through <c>config.vdf</c> was dropped when Steam rewrote that file at
/// launch (the game started straight from Proton Hotfix, in the host namespace), and editing appinfo's
/// launch entries would have to lie about the executable, which makes Steam stop treating the app as a
/// Windows game and skip Proton entirely. <c>LaunchOptions</c> is a field Steam knows and preserves, so a
/// value written while the client is stopped survives.
///
/// Steam rewrites localconfig.vdf on exit, so writes happen with Steam closed; the caller's toggle stops
/// and restarts it through <see cref="SteamService"/>.
/// </remarks>
public sealed class OfflineModeService(SteamService steam, ILogger<OfflineModeService> log)
{
    /// <summary>Our marker. Present in a launch-options string exactly when offline mode is on.</summary>
    internal const string Wrapper = "unshare --user --map-root-user --net -- %command%";

    /// <summary>
    /// The app's launch options with the wrapper added, keeping whatever the user already had (so
    /// <c>--offline</c> or <c>-novid</c> still reach the game).
    /// </summary>
    internal static string AddWrapper(string? existing)
    {
        string rest = (existing ?? string.Empty).Trim();
        if (HasWrapper(rest)) return rest;
        return rest.Length == 0 ? Wrapper : $"{Wrapper} {rest}";
    }

    /// <summary>The app's launch options with the wrapper removed and the user's own arguments kept.</summary>
    internal static string RemoveWrapper(string? existing)
    {
        string text = (existing ?? string.Empty).Trim();
        if (!HasWrapper(text)) return text;
        return text[Wrapper.Length..].Trim();
    }

    internal static bool HasWrapper(string? options) =>
        options is not null && options.Contains("--map-root-user --net", StringComparison.Ordinal);

    public bool IsEnabled(long appId) =>
        ReadOptions(FindLocalConfig(), appId) is { } current && HasWrapper(current);

    /// <summary>
    /// Turns offline mode on or off for one app. Steam is stopped first (it rewrites localconfig on exit)
    /// and restarted afterwards if it was running.
    /// </summary>
    public bool SetEnabled(long appId, bool enabled)
    {
        if (Platform.IsWindows) return false;
        if (FindLocalConfig() is not { } path)
        {
            log.LogWarning("Offline mode needs Steam's localconfig.vdf, which was not found");
            return false;
        }

        // No block yet is normal for a game Steam has never launched; the write path creates one.
        string current = ReadOptions(path, appId) ?? string.Empty;

        // A user string that already uses %command% for something else (mangohud, gamemoderun, prime-run)
        // cannot be prefixed again without changing what those wrappers see. Refuse rather than mangle it.
        if (enabled && current.Contains("%command%", StringComparison.Ordinal) && !HasWrapper(current))
        {
            log.LogWarning("App {AppId} already uses %command% in its launch options; not wrapping it twice", appId);
            return false;
        }

        string desired = enabled ? AddWrapper(current) : RemoveWrapper(current);

        bool wasRunning = SteamService.IsSteamRunning();
        if (wasRunning) steam.StopSteam();

        bool ok;
        try
        {
            ok = WriteOptions(path, appId, desired);
        }
        finally
        {
            if (wasRunning) steam.StartSteam();
        }

        if (ok)
            log.LogInformation("Offline mode {State} for {AppId}", enabled ? "enabled" : "disabled", appId);
        return ok;
    }

    // ── localconfig ─────────────────────────────────────────────────

    /// <summary>
    /// The signed-in account's localconfig. Several accounts can exist; the most recently written one is
    /// the one the running client is using.
    /// </summary>
    private string? FindLocalConfig()
    {
        try
        {
            string? root = steam.EffectivePath;
            if (root is null) return null;
            string userdata = Path.Combine(root, "userdata");
            if (!Directory.Exists(userdata)) return null;

            return Directory.EnumerateDirectories(userdata)
                .Select(d => Path.Combine(d, "config", "localconfig.vdf"))
                .Where(File.Exists)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch { return null; }
    }

    private static string? ReadOptions(string? path, long appId)
    {
        if (path is null || !File.Exists(path)) return null;
        try
        {
            var lines = File.ReadAllLines(path);
            if (FindAppBlock(lines, appId, out int open, out int close) is false) return null;

            for (int i = open; i < close; i++)
            {
                string t = lines[i].Trim();
                if (!t.StartsWith("\"LaunchOptions\"", StringComparison.Ordinal)) continue;
                int first = t.IndexOf('"', 15);
                int last = t.LastIndexOf('"');
                return first > 0 && last > first ? t[(first + 1)..last] : string.Empty;
            }
            return string.Empty;   // block exists, field doesn't: no launch options set
        }
        catch { return null; }
    }

    private bool WriteOptions(string path, long appId, string value)
    {
        try
        {
            var lines = new List<string>(File.ReadAllLines(path));
            string escaped = value.Replace("\\", "\\\\").Replace("\"", "\\\"");
            bool found = FindAppBlock(lines, appId, out int open, out int close);

            if (!found)
            {
                if (!FindAppsBlock(lines, out int appsOpen, out int appsClose)) return false;
                int tabs = lines[appsOpen].TakeWhile(c => c == '\t').Count();
                string entryIndent = new string('\t', tabs + 1);
                string fieldIndent = new string('\t', tabs + 2);
                lines.InsertRange(appsClose, new[]
                {
                    $"{entryIndent}\"{appId}\"",
                    $"{entryIndent}{{",
                    $"{fieldIndent}\"LaunchOptions\"\t\t\"{escaped}\"",
                    $"{entryIndent}}}",
                });
            }
            else
            {
                int at = -1;
                for (int i = open; i < close; i++)
                    if (lines[i].Trim().StartsWith("\"LaunchOptions\"", StringComparison.Ordinal)) { at = i; break; }

                if (at >= 0)
                {
                    int tabs = lines[at].TakeWhile(c => c == '\t').Count();
                    lines[at] = $"{new string('\t', tabs)}\"LaunchOptions\"\t\t\"{escaped}\"";
                }
                else
                {
                    int tabs = lines[open].TakeWhile(c => c == '\t').Count();
                    lines.Insert(close, $"{new string('\t', tabs + 1)}\"LaunchOptions\"\t\t\"{escaped}\"");
                }
            }

            string text = string.Join("\n", lines) + "\n";
            if (!Balanced(text)) return false;

            File.WriteAllText(path, text, Encoding.UTF8);
            return true;
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Could not write offline launch options");
            return false;
        }
    }

    /// <summary>The app's block inside the "apps" table. Indices are line numbers of its braces.</summary>
    private static bool FindAppBlock(IReadOnlyList<string> lines, long appId, out int open, out int close)
    {
        open = close = -1;
        if (!FindAppsBlock(lines, out int appsOpen, out int appsClose)) return false;

        for (int i = appsOpen + 1; i < appsClose; i++)
        {
            if (lines[i].Trim() != $"\"{appId}\"") continue;
            int end = BlockEnd(lines, i, appsClose);
            if (end < 0) continue;
            open = i;
            close = end;
            return true;
        }
        return false;
    }

    /// <summary>The "apps" table holding per-app settings, told apart from same-named tables elsewhere.</summary>
    private static bool FindAppsBlock(IReadOnlyList<string> lines, out int open, out int close)
    {
        open = close = -1;
        for (int i = 0; i < lines.Count; i++)
        {
            if (lines[i].Trim() != "\"apps\"") continue;
            int brace = NextBrace(lines, i);
            if (brace < 0) continue;
            int end = BlockEnd(lines, brace, lines.Count);
            if (end < 0) continue;
            open = brace;
            close = end;
            // The right table is the one that holds numeric app ids; the first is enough in practice.
            return true;
        }
        return false;
    }

    private static int NextBrace(IReadOnlyList<string> lines, int from)
    {
        for (int i = from + 1; i < Math.Min(lines.Count, from + 3); i++)
            if (lines[i].Trim() == "{") return i;
        return -1;
    }

    private static int BlockEnd(IReadOnlyList<string> lines, int braceLine, int limit)
    {
        int depth = 0;
        for (int i = braceLine; i < limit; i++)
        {
            depth += lines[i].Count(c => c == '{');
            depth -= lines[i].Count(c => c == '}');
            if (depth == 0) return i;
        }
        return -1;
    }

    private static bool Balanced(string text)
    {
        int depth = 0;
        foreach (char c in text)
        {
            if (c == '{') depth++;
            else if (c == '}' && --depth < 0) return false;
        }
        return depth == 0;
    }
}
