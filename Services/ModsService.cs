using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qt.Quick;

namespace questie.Services
{
    // one thing the mods page can install. kind is "apk", "magisk" or "link".
    internal sealed record ModEntry(
        string Id,
        string Name,
        string Kind,
        string Description,
        string Credit,
        string Page,
        string Repo = "",
        string AssetPattern = "",
        string Package = "",
        string ModuleId = "",
        bool AllowPrerelease = false,
        bool NeedsZygisk = false,
        bool Quest1Only = false);

    [QmlElement(Name = "Mods", Singleton = true)]
    public class ModsService : ObservableObject
    {
        // the order is the order to install them in: vector first, then the apps that need it.
        private static readonly ModEntry[] Catalog =
        [
            new("vector", "Vector", "magisk",
                "the Xposed framework QuestEnhancer runs in. turns on Zygisk too. needs Magisk.",
                "JingMatrix", "https://github.com/JingMatrix/Vector",
                Repo: "JingMatrix/Vector", AssetPattern: @"^Vector-.*\.zip$",
                ModuleId: "zygisk_vector", NeedsZygisk: true),
            new("questenhancer", "QuestEnhancer", "apk",
                "unlocks hidden SystemUX features and holds the Quest 1 fixes (its manager app installs those). enable it in Vector afterwards.",
                "Anonymous950, Bubbagum88", "https://github.com/Bubbagum88/QuestEnhancer",
                Repo: "Bubbagum88/QuestEnhancer", AssetPattern: @"^QuestEnhancer-.*\.apk$",
                Package: "org.codeberg.anonymous950.questenhancer", Quest1Only: true),
            new("betta", "Betta (alpha)", "apk",
                "open-source replacement for Meta's system UI, installed as a normal app. alpha.",
                "Bubbagum88", "https://github.com/Bubbagum88/betta-quest",
                Repo: "Bubbagum88/betta-quest", AssetPattern: @"^betta-r\d+-[0-9a-f]+\.apk$",
                Package: "io.github.bubbagum88.betta", AllowPrerelease: true, Quest1Only: true),
            new("q1-modules", "Juspertinry's Quest 1 modules", "link",
                "90 Hz (patched boot.img + module), Quest 2 controller pairing and more. flashes a boot image, so follow the guide by hand.",
                "Juspertinry", "https://github.com/Juspertinry/q1-modules/releases", Quest1Only: true),
            new("classic-hands", "Classic Quest Hands", "link",
                "brings back the ghost hands in the home instead of the avatar arms.",
                "LittlePhia", "https://github.com/LittlePhia/ClassicQuestHands", Quest1Only: true),
        ];

        private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = true })
        {
            Timeout = TimeSpan.FromSeconds(60),
        };

        static ModsService()
        {
            Http.DefaultRequestHeaders.UserAgent.ParseAdd($"Questie/{Program.Version}");
        }

        private readonly Dictionary<string, string> _state = new();
        private bool _busy;
        private double _progress = -1;
        private string _status = "press refresh to see what's installed.";
        private string _log = "";
        private string _catalogJson = "[]";
        private CancellationTokenSource? _cts;

        public ModsService() => _catalogJson = BuildJson();

        public bool Busy { get => _busy; private set => Set(ref _busy, value); }
        public double Progress { get => _progress; private set => Set(ref _progress, value); }
        public string Status { get => _status; private set => Set(ref _status, value); }
        public string Log { get => _log; private set => Set(ref _log, value); }
        // the catalog with each entry's state, as a json array (parsed in qml).
        public string CatalogJson { get => _catalogJson; private set => Set(ref _catalogJson, value); }

        public void Refresh(string serial, string adbPath)
        {
            if (Busy) return;
            Start("checking what's installed...");
            Task.Run(() => Guarded(() => RefreshAsync(serial, adbPath, Cts().Token)));
        }

        public void Install(string id, string serial, string adbPath)
        {
            if (Busy) return;
            var mod = Find(id);
            if (mod is null || mod.Kind == "link") return;
            Start($"installing {mod.Name}...");
            Task.Run(() => Guarded(async () =>
            {
                var ct = Cts().Token;
                await InstallAsync(mod, serial, adbPath, ct).ConfigureAwait(false);
                // keep the action's own outcome (e.g. "reboot to load it") once the refresh is done
                var outcome = Status;
                await RefreshAsync(serial, adbPath, ct).ConfigureAwait(false);
                Status = outcome;
            }));
        }

        public void Remove(string id, string serial, string adbPath)
        {
            if (Busy) return;
            var mod = Find(id);
            if (mod is null || mod.Kind == "link") return;
            Start($"removing {mod.Name}...");
            Task.Run(() => Guarded(async () =>
            {
                var ct = Cts().Token;
                await RemoveAsync(mod, serial, adbPath, ct).ConfigureAwait(false);
                // keep the action's own outcome (e.g. "reboot to load it") once the refresh is done
                var outcome = Status;
                await RefreshAsync(serial, adbPath, ct).ConfigureAwait(false);
                Status = outcome;
            }));
        }

        public void Cancel()
        {
            try { _cts?.Cancel(); } catch { }
            AppendLog("cancellation requested.");
        }

        private static ModEntry? Find(string id) => Catalog.FirstOrDefault(m => m.Id == id);

        private static string SerialArg(string serial) => string.IsNullOrWhiteSpace(serial) ? "" : $"-s {serial} ";

        private async Task RefreshAsync(string serial, string adb, CancellationToken ct)
        {
            Status = "checking what's installed...";
            var root = await RootCheckAsync(serial, adb, ct).ConfigureAwait(false);
            AppendLog(root ? "root (su) works." : "no root over adb: magisk modules can't be checked or installed.");

            foreach (var mod in Catalog)
            {
                ct.ThrowIfCancellationRequested();
                switch (mod.Kind)
                {
                    case "apk":
                        _state[mod.Id] = await ApkStateAsync(mod, serial, adb, ct).ConfigureAwait(false);
                        break;
                    case "magisk":
                        _state[mod.Id] = root
                            ? await ModuleStateAsync(mod, serial, adb, ct).ConfigureAwait(false)
                            : "needs root";
                        break;
                }
            }
            CatalogJson = BuildJson();
            Status = "done.";
        }

        private async Task<bool> RootCheckAsync(string serial, string adb, CancellationToken ct)
        {
            // the first su from adb shows magisk's prompt on the headset; it has to be allowed there.
            var r = await ToolRunner.RunAsync(adb, $"{SerialArg(serial)}shell su -c id -u", 30000, null, ct).ConfigureAwait(false);
            return r.Output.Split('\n').Any(l => l.Trim() == "0");
        }

        // runs a script as root from a pushed file, so nothing has to survive windows' and adb's quoting.
        private static async Task<CommandResult> RootScriptAsync(string serial, string adb, string script, Action<string>? onOutput, CancellationToken ct)
        {
            var s = SerialArg(serial);
            var local = Path.Combine(Path.GetTempPath(), "questie", $"run-{Guid.NewGuid():N}.sh");
            Directory.CreateDirectory(Path.GetDirectoryName(local)!);
            await File.WriteAllTextAsync(local, script.Replace("\r\n", "\n"), ct).ConfigureAwait(false);
            try
            {
                const string remote = "/data/local/tmp/questie-run.sh";
                var push = await ToolRunner.RunAsync(adb, $"{s}push {ToolRunner.Quote(local)} {remote}", 30000, null, ct).ConfigureAwait(false);
                if (push.ExitCode != 0) throw new InvalidOperationException($"adb push failed: {push.Output.Trim()}");
                var r = await ToolRunner.RunAsync(adb, $"{s}shell su -c sh {remote}", 300000, onOutput, ct).ConfigureAwait(false);
                await ToolRunner.RunAsync(adb, $"{s}shell rm -f {remote}", 30000, null, ct).ConfigureAwait(false);
                return r;
            }
            finally
            {
                try { File.Delete(local); } catch { }
            }
        }

        private static async Task<string> ApkStateAsync(ModEntry mod, string serial, string adb, CancellationToken ct)
        {
            var r = await ToolRunner.RunAsync(adb, $"{SerialArg(serial)}shell dumpsys package {mod.Package}", 30000, null, ct).ConfigureAwait(false);
            var m = Regex.Match(r.Output, @"versionName=(\S+)");
            if (!r.Output.Contains($"Package [{mod.Package}]") || !m.Success) return "not installed";
            return $"installed {m.Groups[1].Value}";
        }

        private static async Task<string> ModuleStateAsync(ModEntry mod, string serial, string adb, CancellationToken ct)
        {
            var dir = $"/data/adb/modules/{mod.ModuleId}";
            var r = await RootScriptAsync(serial, adb, $"cat {dir}/module.prop; ls {dir}\n", null, ct).ConfigureAwait(false);
            var v = Regex.Match(r.Output, @"^version=(.*)$", RegexOptions.Multiline);
            if (!v.Success) return "not installed";
            var lines = r.Output.Split('\n').Select(l => l.Trim()).ToHashSet();
            if (lines.Contains("remove")) return "removed at next reboot";
            if (lines.Contains("disable")) return $"installed {v.Groups[1].Value.Trim()} (disabled)";
            return $"installed {v.Groups[1].Value.Trim()}";
        }

        private async Task InstallAsync(ModEntry mod, string serial, string adb, CancellationToken ct)
        {
            if (mod.Kind == "magisk" && !await RootCheckAsync(serial, adb, ct).ConfigureAwait(false))
                throw new InvalidOperationException("root over adb is needed. allow the magisk prompt on the headset (or turn on shell in magisk's superuser tab), then try again.");

            var (url, name, size, sha256, tag) = await LatestAssetAsync(mod, ct).ConfigureAwait(false);
            AppendLog($"{mod.Name}: release {tag}, {name} ({size} bytes)");
            var file = await DownloadAsync(url, name, size, sha256, ct).ConfigureAwait(false);
            var s = SerialArg(serial);

            if (mod.Kind == "apk")
            {
                Status = $"installing {name}...";
                var r = await ToolRunner.RunAsync(adb, $"{s}install -r {ToolRunner.Quote(file)}", 300000, AppendOutput, ct).ConfigureAwait(false);
                if (r.Output.Contains("INSTALL_FAILED_UPDATE_INCOMPATIBLE"))
                    throw new InvalidOperationException($"a copy of {mod.Name} signed with another key is installed. remove it first (its settings go with it), then install again.");
                if (r.ExitCode != 0 || !r.Output.Contains("Success"))
                    throw new InvalidOperationException("adb install failed. see log.");
                Status = $"{mod.Name} installed.";
                AppendLog("done.");
                return;
            }

            var tmp = $"/data/local/tmp/questie-{mod.Id}.zip";
            Status = $"pushing {name}...";
            var push = await ToolRunner.RunAsync(adb, $"{s}push {ToolRunner.Quote(file)} {tmp}", 300000, AppendOutput, ct).ConfigureAwait(false);
            if (push.ExitCode != 0) throw new InvalidOperationException("adb push failed. see log.");

            var script = "";
            if (mod.NeedsZygisk)
            {
                AppendLog("turning on zygisk (takes effect after a reboot)");
                script += "magisk --sqlite \"REPLACE INTO settings (key,value) VALUES('zygisk',1)\"\n";
            }
            script += $"magisk --install-module {tmp}\necho questie-exit=$?\nrm -f {tmp}\n";

            Status = $"installing {mod.Name} with magisk...";
            var inst = await RootScriptAsync(serial, adb, script, AppendOutput, ct).ConfigureAwait(false);
            if (!inst.Output.Contains("questie-exit=0"))
                throw new InvalidOperationException("magisk could not install the module. see log.");
            Status = $"{mod.Name} installed. reboot the headset to load it.";
            AppendLog("done. reboot the headset to load it.");
        }

        private async Task RemoveAsync(ModEntry mod, string serial, string adb, CancellationToken ct)
        {
            var s = SerialArg(serial);
            if (mod.Kind == "apk")
            {
                var r = await ToolRunner.RunAsync(adb, $"{s}uninstall {mod.Package}", 120000, AppendOutput, ct).ConfigureAwait(false);
                if (!r.Output.Contains("Success")) throw new InvalidOperationException("adb uninstall failed. see log.");
                Status = $"{mod.Name} removed.";
                AppendLog("done.");
                return;
            }

            // magisk's own way: the module is deleted at the next boot, and can be restored until then from the magisk app.
            var dir = $"/data/adb/modules/{mod.ModuleId}";
            var m = await RootScriptAsync(serial, adb, $"test -d {dir} && touch {dir}/remove && echo questie-ok\n", AppendOutput, ct).ConfigureAwait(false);
            if (!m.Output.Contains("questie-ok")) throw new InvalidOperationException("could not mark the module for removal (is it installed, and does su work?).");
            Status = $"{mod.Name} will be removed at the next reboot.";
            AppendLog("marked for removal. reboot the headset to finish.");
        }

        // newest release with a matching asset; returns the asset's sha256 when github lists one.
        private async Task<(string url, string name, long size, string sha256, string tag)> LatestAssetAsync(ModEntry mod, CancellationToken ct)
        {
            Status = $"looking up {mod.Name}'s latest release...";
            var json = await Http.GetStringAsync($"https://api.github.com/repos/{mod.Repo}/releases?per_page=20", ct).ConfigureAwait(false);
            var pattern = new Regex(mod.AssetPattern, RegexOptions.IgnoreCase);
            foreach (var rel in JsonNode.Parse(json)!.AsArray())
            {
                if (rel is null || (bool?)rel["draft"] == true) continue;
                if (!mod.AllowPrerelease && (bool?)rel["prerelease"] == true) continue;
                var assets = rel["assets"]!.AsArray()
                    .Where(a => a is not null && pattern.IsMatch((string?)a["name"] ?? ""))
                    // when there are several (debug/release builds), take the release one.
                    .OrderByDescending(a => ((string?)a!["name"] ?? "").Contains("release", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (assets.Count == 0) continue;
                var a = assets[0]!;
                var digest = (string?)a["digest"] ?? "";
                var sha = digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? digest[7..] : "";
                return ((string)a["browser_download_url"]!, (string)a["name"]!, (long?)a["size"] ?? -1, sha, (string?)rel["tag_name"] ?? "?");
            }
            throw new InvalidOperationException($"no release of {mod.Repo} has a file matching {mod.AssetPattern}.");
        }

        private async Task<string> DownloadAsync(string url, string name, long size, string sha256, CancellationToken ct)
        {
            var dir = Path.Combine(Path.GetTempPath(), "questie", "mods");
            Directory.CreateDirectory(dir);
            var dest = Path.Combine(dir, Path.GetFileName(name));
            Status = $"downloading {name}...";
            AppendLog($"downloading {url}");

            using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            var total = resp.Content.Headers.ContentLength ?? size;
            await using (var net = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var file = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                using var sha = SHA256.Create();
                var buffer = new byte[81920];
                long done = 0;
                int read;
                while ((read = await net.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    sha.TransformBlock(buffer, 0, read, buffer, 0);
                    await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    done += read;
                    Progress = total > 0 ? (double)done / total : -1;
                }
                sha.TransformFinalBlock(buffer, 0, 0);
                Progress = -1;
                if (size > 0 && done != size)
                    throw new InvalidOperationException($"download incomplete: got {done} of {size} bytes.");
                var actual = Convert.ToHexString(sha.Hash ?? []).ToLowerInvariant();
                if (sha256.Length > 0)
                {
                    if (!actual.Equals(sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"hash mismatch: github says {sha256}, got {actual}.");
                    AppendLog("sha256 matches github's.");
                }
                else
                {
                    AppendLog($"github lists no hash for this file; sha256 {actual}");
                }
            }
            return dest;
        }

        private string BuildJson()
        {
            var arr = new JsonArray();
            foreach (var m in Catalog)
            {
                arr.Add(new JsonObject
                {
                    ["id"] = m.Id,
                    ["name"] = m.Name,
                    ["kind"] = m.Kind,
                    ["description"] = m.Description,
                    ["credit"] = m.Credit,
                    ["page"] = m.Page,
                    ["quest1Only"] = m.Quest1Only,
                    ["state"] = m.Kind == "link" ? "" : _state.GetValueOrDefault(m.Id, "unknown"),
                });
            }
            return arr.ToJsonString();
        }

        private CancellationTokenSource Cts()
        {
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            return _cts;
        }

        private void Start(string status)
        {
            Busy = true;
            Progress = -1;
            Status = status;
            Log = "";
            AppendLog(status);
        }

        private async Task Guarded(Func<Task> work)
        {
            try
            {
                await work().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Status = "cancelled.";
                AppendLog("operation cancelled.");
            }
            catch (Exception ex)
            {
                Status = $"failed: {ex.Message}";
                AppendLog($"error: {ex.Message}");
            }
            finally
            {
                Busy = false;
                Progress = -1;
            }
        }

        private void AppendLog(string line)
        {
            var next = string.IsNullOrEmpty(Log) ? line : $"{Log}\n{line}";
            if (next.Length > 30000) next = next[^30000..];
            Log = next;
        }

        private void AppendOutput(string line) => AppendLog($"  {line}");
    }
}
