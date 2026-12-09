using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using ConsoleTools;
using Extism.Sdk;
using Extism.Sdk.Native;
using Newtonsoft.Json;
using Pannella.Helpers;
using Pannella.Models;
using Pannella.Models.Plugins;

namespace Pannella.Services;

public class PluginService : Base, IPluginService
{
    private const string WASM_FILE = "plugin.wasm";
    private const string MANIFEST_FILE = "plugin.json";
    private const string INSTALL_INFO_FILE = "installed.json";

    private static readonly Regex RepoSpecRegex = new(
        @"^(?:https?://github\.com/)?(?<owner>[\w\-\.]+)/(?<repo>[\w\-\.]+?)(?:\.git)?/?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly string pluginsDirectory;
    private readonly string installPath;
    private readonly string pluginDataRoot;
    private readonly string githubToken;

    private static readonly JsonSerializerSettings JsonSettings = new()
    {
        Converters = { new PluginMessageConverter(), new HostMessageConverter() },
    };

    public PluginService(string pluginsDirectory, string installPath, string pluginDataRoot, string githubToken = null)
    {
        this.pluginsDirectory = pluginsDirectory;
        this.installPath = installPath;
        this.pluginDataRoot = pluginDataRoot;
        this.githubToken = githubToken;
    }

    public List<PluginDescriptor> Discover()
    {
        var result = new List<PluginDescriptor>();

        if (string.IsNullOrEmpty(pluginsDirectory) || !Directory.Exists(pluginsDirectory))
            return result;

        foreach (var dir in Directory.EnumerateDirectories(pluginsDirectory))
        {
            var wasm = Path.Combine(dir, WASM_FILE);
            var json = Path.Combine(dir, MANIFEST_FILE);

            if (!File.Exists(wasm) || !File.Exists(json))
                continue;

            PluginManifest manifest;
            try
            {
                manifest = JsonConvert.DeserializeObject<PluginManifest>(File.ReadAllText(json));
            }
            catch (Exception ex)
            {
                WriteMessage($"Skipping plugin '{Path.GetFileName(dir)}': invalid plugin.json ({ex.Message})");
                continue;
            }

            if (manifest == null || string.IsNullOrWhiteSpace(manifest.Name))
            {
                WriteMessage($"Skipping plugin '{Path.GetFileName(dir)}': plugin.json missing required 'name' field");
                continue;
            }

            var installInfo = TryReadInstallInfo(dir);

            result.Add(new PluginDescriptor
            {
                WasmPath = wasm,
                DirectoryName = Path.GetFileName(dir),
                PluginDirectory = dir,
                DisplayName = manifest.Name,
                Description = manifest.Description,
                LogoUrl = manifest.LogoUrl,
                AllowedHosts = manifest.AllowedHosts ?? new List<string>(),
                Repo = installInfo?.Repo,
                InstalledTag = installInfo?.ReleaseTag,
            });
        }

        return result.OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static bool TryParseRepoSpec(string spec, out string owner, out string repo)
    {
        owner = repo = null;
        if (string.IsNullOrWhiteSpace(spec))
            return false;

        var m = RepoSpecRegex.Match(spec.Trim());
        if (!m.Success)
            return false;

        owner = m.Groups["owner"].Value;
        repo = m.Groups["repo"].Value;
        return true;
    }

    public static string NormalizeRepoSlug(string spec)
    {
        return TryParseRepoSpec(spec, out var owner, out var repo) ? $"{owner}/{repo}" : null;
    }

    public static string DirectoryNameFor(string slug)
    {
        return TryParseRepoSpec(slug, out var owner, out var repo) ? $"{owner}.{repo}" : null;
    }

    public PluginDescriptor FindByRepo(string repoSpec)
    {
        var slug = NormalizeRepoSlug(repoSpec);
        if (slug == null)
            return null;

        var dir = DirectoryNameFor(slug);

        return Discover().FirstOrDefault(p =>
            string.Equals(p.Repo, slug, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p.DirectoryName, dir, StringComparison.OrdinalIgnoreCase));
    }

    public PluginDescriptor FindByName(string nameOrDirectory)
    {
        if (string.IsNullOrWhiteSpace(nameOrDirectory))
            return null;

        var plugins = Discover();

        return plugins.FirstOrDefault(p => string.Equals(p.DisplayName, nameOrDirectory, StringComparison.OrdinalIgnoreCase))
            ?? plugins.FirstOrDefault(p => string.Equals(p.DirectoryName, nameOrDirectory, StringComparison.OrdinalIgnoreCase));
    }

    public bool InstallFromGithub(string repoSpec)
    {
        if (string.IsNullOrWhiteSpace(repoSpec))
        {
            WriteMessage("Repo spec is empty.");
            return false;
        }

        if (!TryParseRepoSpec(repoSpec, out var owner, out var repo))
        {
            WriteMessage($"Could not parse '{repoSpec}'. Expected 'owner/repo' or a github.com URL.");
            return false;
        }

        var slug = $"{owner}/{repo}";

        WriteMessage($"Fetching latest release of {slug}...");
        var release = FetchLatestRelease(owner, repo, $"Could not fetch release info for {slug}");
        if (release == null)
            return false;

        var wasmAsset = release.assets?.FirstOrDefault(a => string.Equals(a.name, WASM_FILE, StringComparison.OrdinalIgnoreCase));
        var jsonAsset = release.assets?.FirstOrDefault(a => string.Equals(a.name, MANIFEST_FILE, StringComparison.OrdinalIgnoreCase));

        if (wasmAsset == null || jsonAsset == null)
        {
            WriteMessage($"Release {release.tag_name} of {slug} is missing plugin.wasm and/or plugin.json assets.");
            return false;
        }

        var targetDir = Path.Combine(pluginsDirectory, DirectoryNameFor(slug));
        var targetExisted = Directory.Exists(targetDir);

        // Download to a staging folder first, so a plugin that is refused (or fails verification)
        // never replaces the version that is already installed.
        var stagingDir = Path.Combine(Path.GetTempPath(), $"pupdate-plugin-{Guid.NewGuid():N}");

        try
        {
            Directory.CreateDirectory(stagingDir);

            var stagedWasm = Path.Combine(stagingDir, WASM_FILE);
            var stagedJson = Path.Combine(stagingDir, MANIFEST_FILE);

            WriteMessage($"Downloading {wasmAsset.name} from {release.tag_name}...");
            HttpHelper.Instance.DownloadFile(wasmAsset.browser_download_url, stagedWasm, timeout: 300);
            WriteMessage($"Downloading {jsonAsset.name}...");
            HttpHelper.Instance.DownloadFile(jsonAsset.browser_download_url, stagedJson, timeout: 60);

            if (!VerifyDownload(stagedWasm, wasmAsset) || !VerifyDownload(stagedJson, jsonAsset))
                return false;

            var manifest = TryReadManifest(stagingDir);
            if (manifest == null || string.IsNullOrWhiteSpace(manifest.Name))
            {
                WriteMessage($"Release {release.tag_name} of {slug} has a missing or invalid plugin.json.");
                return false;
            }

            var duplicate = FindDuplicateByName(targetDir, manifest.Name);
            if (duplicate != null)
            {
                WriteMessage($"A plugin named '{duplicate.DisplayName}' is already installed at {duplicate.PluginDirectory}.");
                WriteMessage("Uninstall that one first if you want to install from this repo.");
                return false;
            }

            var requestedHosts = manifest.AllowedHosts ?? new List<string>();
            var approvedHosts = targetExisted ? ReadApprovedHosts(targetDir) : new List<string>();
            var newHosts = HostsNeedingApproval(approvedHosts, requestedHosts);

            WriteMessage($"Network access requested by {manifest.Name}: {FormatHosts(requestedHosts)}");

            if (newHosts.Count > 0 && !ConfirmHosts(manifest.Name, newHosts, targetExisted))
            {
                WriteMessage(targetExisted
                    ? $"Update of {manifest.Name} to {release.tag_name} skipped: it requests network access you have not approved."
                    : $"Install of {manifest.Name} cancelled.");
                return false;
            }

            Directory.CreateDirectory(targetDir);
            File.Move(stagedWasm, Path.Combine(targetDir, WASM_FILE), true);
            File.Move(stagedJson, Path.Combine(targetDir, MANIFEST_FILE), true);

            WriteInstallInfo(targetDir, new PluginInstallInfo
            {
                Repo = slug,
                ReleaseTag = release.tag_name,
                InstalledAt = DateTime.UtcNow.ToString("o"),
                ApprovedHosts = requestedHosts.ToList(),
            });

            WriteMessage($"Installed {slug} ({release.tag_name}) to {targetDir}");
            return true;
        }
        catch (Exception ex)
        {
            if (!targetExisted)
                TryDelete(targetDir);
            WriteMessage($"Install failed: {ex.Message}");
            return false;
        }
        finally
        {
            TryDelete(stagingDir);
        }
    }

    // Decides whether a plugin may use network hosts it has not been approved for. Set by the TUI;
    // when null the console is used. Arguments: plugin name, hosts to approve, true if this is an update.
    public static Func<string, IReadOnlyList<string>, bool, bool> HostApprovalHandler;

    /// <summary>Hosts in <paramref name="requested"/> that are not already in <paramref name="approved"/>.</summary>
    public static List<string> HostsNeedingApproval(IEnumerable<string> approved, IEnumerable<string> requested)
    {
        var known = new HashSet<string>(
            (approved ?? Enumerable.Empty<string>()).Select(h => h?.Trim()).Where(h => !string.IsNullOrEmpty(h)),
            StringComparer.OrdinalIgnoreCase);

        return (requested ?? Enumerable.Empty<string>())
            .Select(h => h?.Trim())
            .Where(h => !string.IsNullOrEmpty(h) && !known.Contains(h))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static string FormatHosts(IEnumerable<string> hosts)
    {
        var list = (hosts ?? Enumerable.Empty<string>()).Where(h => !string.IsNullOrWhiteSpace(h)).ToList();

        return list.Count == 0 ? "none" : string.Join(", ", list);
    }

    // Hosts already approved for an installed plugin. Installs made before approvals were recorded
    // fall back to the hosts in the installed plugin.json, so existing users are not re-prompted.
    private static List<string> ReadApprovedHosts(string dir)
    {
        return TryReadInstallInfo(dir)?.ApprovedHosts
            ?? TryReadManifest(dir)?.AllowedHosts
            ?? new List<string>();
    }

    private bool VerifyDownload(string path, Models.Github.Asset asset)
    {
        switch (Util.CheckAssetDigest(path, asset.digest))
        {
            case Util.DigestResult.Mismatch:
                WriteMessage($"{asset.name} does not match the checksum published by GitHub. Aborting.");
                return false;

            case Util.DigestResult.Valid:
                return true;

            default:
                WriteMessage($"Warning: no usable checksum published for {asset.name}; download was not verified.");
                return true;
        }
    }

    private bool ConfirmHosts(string pluginName, IReadOnlyList<string> hosts, bool isUpdate)
    {
        // Unattended runs cannot ask. A new install was explicitly requested (or is an auto-run
        // plugin the user already chose), so it proceeds with the hosts logged above. An update
        // that widens network access is skipped and the installed version is kept.
        if (ServiceHelper.Unattended)
            return !isUpdate;

        if (HostApprovalHandler != null)
            return HostApprovalHandler(pluginName, hosts, isUpdate);

        if (Console.IsInputRedirected)
            return !isUpdate;

        WriteMessage(isUpdate
            ? $"This update of {pluginName} requests network access to hosts it was not approved for: {FormatHosts(hosts)}"
            : $"{pluginName} requests network access to: {FormatHosts(hosts)}");
        Console.Write("Allow this? [y/N] ");

        var answer = Console.ReadLine()?.Trim();

        return string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase);
    }

    public bool Uninstall(PluginDescriptor descriptor)
    {
        if (descriptor == null || string.IsNullOrEmpty(descriptor.PluginDirectory))
        {
            WriteMessage("Nothing to uninstall.");
            return false;
        }

        try
        {
            Directory.Delete(descriptor.PluginDirectory, recursive: true);
            WriteMessage($"Uninstalled '{descriptor.DisplayName}' from {descriptor.PluginDirectory}.");
            return true;
        }
        catch (Exception ex)
        {
            WriteMessage($"Uninstall failed: {ex.Message}");
            return false;
        }
    }

    private PluginDescriptor FindDuplicateByName(string excludeDir, string newName)
    {
        if (string.IsNullOrEmpty(newName))
            return null;

        return Discover()
            .FirstOrDefault(p =>
                !string.Equals(p.PluginDirectory, excludeDir, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(p.DisplayName, newName, StringComparison.OrdinalIgnoreCase));
    }

    private static PluginManifest TryReadManifest(string dir)
    {
        var path = Path.Combine(dir, MANIFEST_FILE);
        if (!File.Exists(path))
            return null;
        try
        {
            return JsonConvert.DeserializeObject<PluginManifest>(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    private static void TryDelete(string dir)
    {
        try { Directory.Delete(dir, recursive: true); }
        catch { /* best effort */ }
    }

    // Returns the new release tag if an update is available, otherwise null.
    public string CheckForUpdate(PluginDescriptor descriptor)
    {
        if (string.IsNullOrEmpty(descriptor?.Repo))
            return null;

        var parts = descriptor.Repo.Split('/');
        if (parts.Length != 2)
            return null;

        var release = FetchLatestRelease(parts[0], parts[1], $"Could not check {descriptor.Repo} for updates");
        if (release == null)
            return null;

        if (string.Equals(release.tag_name, descriptor.InstalledTag, StringComparison.OrdinalIgnoreCase))
            return null;

        return release.tag_name;
    }

    private Models.Github.Release FetchLatestRelease(string owner, string repo, string errorPrefix)
    {
        if (!string.IsNullOrEmpty(githubToken))
        {
            try
            {
                return GithubApiService.GetLatestRelease(owner, repo, githubToken);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                WriteMessage("Token was rejected for this repo (likely a fine-grained PAT). Retrying anonymously...");
            }
            catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                WriteMessage($"{errorPrefix}: repo or 'latest' release not found (404).");
                return null;
            }
            catch (Exception ex)
            {
                WriteMessage($"{errorPrefix}: {ex.Message}");
                return null;
            }
        }

        return SafeCall(() => GithubApiService.GetLatestRelease(owner, repo, null), errorPrefix);
    }

    public bool Update(PluginDescriptor descriptor)
    {
        if (string.IsNullOrEmpty(descriptor?.Repo))
        {
            WriteMessage($"Plugin '{descriptor?.DisplayName}' has no recorded repo to update from.");
            return false;
        }

        return InstallFromGithub(descriptor.Repo);
    }

    private static PluginInstallInfo TryReadInstallInfo(string dir)
    {
        var path = Path.Combine(dir, INSTALL_INFO_FILE);
        if (!File.Exists(path))
            return null;
        try
        {
            return JsonConvert.DeserializeObject<PluginInstallInfo>(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    private static void WriteInstallInfo(string dir, PluginInstallInfo info)
    {
        File.WriteAllText(Path.Combine(dir, INSTALL_INFO_FILE),
            JsonConvert.SerializeObject(info, Formatting.Indented));
    }

    private T SafeCall<T>(Func<T> call, string errorPrefix) where T : class
    {
        try
        {
            return call();
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Forbidden)
        {
            WriteMessage($"{errorPrefix}: GitHub returned 403 (rate limited).");
            return null;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            WriteMessage($"{errorPrefix}: repo or 'latest' release not found (404).");
            return null;
        }
        catch (Exception ex)
        {
            WriteMessage($"{errorPrefix}: {ex.Message}");
            return null;
        }
    }

    // Host I/O hooks: let a front-end (e.g. the TUI) redirect plugin output and interactive
    // prompts away from the Console. Default to the Console behavior the classic menu relies on.
    public static Action<string> OutputHandler = Console.Write;
    public static Func<ChoicePluginMessage, HostMessage> ChoiceHandler;
    public static Func<TextPluginMessage, HostMessage> TextHandler;

    public PluginRunResult Run(PluginDescriptor descriptor, bool unattended = false)
    {
        if (descriptor == null || !File.Exists(descriptor.WasmPath))
        {
            WriteMessage($"Plugin not found: {descriptor?.WasmPath}");
            return PluginRunResult.NotFound;
        }

        bool killPrompts = unattended ||
            (ChoiceHandler == null && TextHandler == null && Console.IsInputRedirected);
        bool needsInput = false;
        int killsSent = 0;

        HostFunction openUrl = null;
        HostFunction printMsg = null;
        Plugin plugin = null;

        try
        {
            var manifest = new Manifest(new PathWasmSource(descriptor.WasmPath));
            if (!string.IsNullOrEmpty(installPath) && Directory.Exists(installPath))
                manifest.AllowedPaths.Add(installPath, "pocket");

            var hostFolder = EnsureHostFolder(descriptor);
            if (hostFolder != null)
                manifest.AllowedPaths.Add(hostFolder, "host");

            foreach (var allowed in descriptor.AllowedHosts)
                manifest.AllowedHosts.Add(allowed);

            manifest.Timeout = TimeSpan.FromMinutes(5);
            manifest.Config ??= new Dictionary<string, string>();
            manifest.Config["locale"] = GetLocale();

            openUrl = new HostFunction(
                "open_url",
                new[] { ExtismValType.PTR },
                new[] { ExtismValType.PTR },
                null,
                HandleOpenUrl);

            printMsg = new HostFunction(
                "print_msg",
                new[] { ExtismValType.PTR },
                new[] { ExtismValType.PTR },
                null,
                HandlePrintMsg);

            Plugin.ConfigureCustomLogging(LogLevel.Info);
            plugin = new Plugin(manifest, new[] { openUrl, printMsg }, withWasi: true);

            WriteMessage($"Running plugin: {descriptor.DisplayName}");

            var msg = CallPlugin(plugin, "start", null);
            while (msg is not ExitPluginMessage)
            {
                DrainLogs();

                HostMessage reply;

                if (killPrompts && msg is ChoicePluginMessage or TextPluginMessage)
                {
                    if (!needsInput)
                    {
                        needsInput = true;
                        WriteMessage($"Plugin '{descriptor.DisplayName}' needs input; skipping (unattended).");
                    }

                    if (++killsSent > 3)
                        break;

                    reply = new KillHostMessage();
                }
                else
                {
                    reply = msg switch
                    {
                        ChoicePluginMessage c => PromptChoice(c),
                        TextPluginMessage t => PromptText(t),
                        _ => new KillHostMessage(),
                    };
                }

                // Per pocket-plugin README: sending Kill notifies the plugin
                // to wind down, but the plugin may run cleanup / confirmation
                // logic before returning Exit. Stay in the loop and keep
                // responding to whatever it asks for until it returns Exit.
                // The manifest Timeout is the backstop if a plugin misbehaves.
                msg = CallPlugin(plugin, "handle_response", reply);
            }

            DrainLogs();
            WriteMessage($"Plugin finished: {descriptor.DisplayName}");
        }
        catch (Exception ex)
        {
            WriteMessage($"Plugin error: {ex.Message}");
            return PluginRunResult.Failed;
        }
        finally
        {
            plugin?.Dispose();
            openUrl?.Dispose();
            printMsg?.Dispose();
        }

        return needsInput ? PluginRunResult.NeedsInput : PluginRunResult.Completed;
    }

    private static string GetLocale()
    {
        var name = CultureInfo.CurrentUICulture.Name;
        if (!string.IsNullOrEmpty(name))
            return name;

        foreach (var variable in new[] { "LC_ALL", "LC_MESSAGES", "LANG" })
        {
            var value = Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrEmpty(value) || value.StartsWith("C", StringComparison.Ordinal))
                continue;

            return value.Split('.')[0].Split('@')[0].Replace('_', '-');
        }

        return "en-US";
    }

    private string EnsureHostFolder(PluginDescriptor descriptor)
    {
        if (string.IsNullOrEmpty(pluginDataRoot) || string.IsNullOrEmpty(descriptor.DirectoryName))
            return null;

        try
        {
            var dir = Path.Combine(pluginDataRoot, descriptor.DirectoryName);
            Directory.CreateDirectory(dir);
            return dir;
        }
        catch (Exception ex)
        {
            WriteMessage($"Could not create plugin host folder: {ex.Message}");
            return null;
        }
    }

    private PluginMessage CallPlugin(Plugin plugin, string fn, HostMessage input)
    {
        var inputJson = input == null ? string.Empty : JsonConvert.SerializeObject(input, JsonSettings);
        var output = plugin.Call(fn, inputJson);
        return JsonConvert.DeserializeObject<PluginMessage>(output, JsonSettings);
    }

    private void DrainLogs()
    {
        Plugin.DrainCustomLogs(line =>
        {
            var trimmed = line?.TrimEnd();
            if (!string.IsNullOrEmpty(trimmed))
                WriteMessage($"[plugin] {trimmed}");
        });
    }

    private HostMessage PromptChoice(ChoicePluginMessage choice)
    {
        if (ChoiceHandler != null)
        {
            return ChoiceHandler(choice);
        }

        string selected = null;
        var menu = new ConsoleMenu()
            .Configure(c =>
            {
                c.Selector = "=>";
                c.EnableWriteTitle = false;
                c.EnableAlphabet = true;
                c.WriteHeaderAction = () => Console.WriteLine(choice.Query);
                c.SelectedItemBackgroundColor = Console.ForegroundColor;
                c.SelectedItemForegroundColor = Console.BackgroundColor;
            });

        foreach (var c in choice.Choices)
        {
            var captured = c;
            menu.Add(captured, thisMenu =>
            {
                selected = captured;
                thisMenu.CloseMenu();
            });
        }
        menu.Add("Cancel", ConsoleMenu.Close);
        menu.Show();

        if (selected == null)
            return new KillHostMessage();

        return new AnswerHostMessage
        {
            Name = choice.Name,
            Value = selected,
        };
    }

    private HostMessage PromptText(TextPluginMessage text)
    {
        if (TextHandler != null)
        {
            return TextHandler(text);
        }

        Console.WriteLine();
        Console.WriteLine(text.Query);
        Console.Write("> ");

        var line = Console.ReadLine();
        if (string.IsNullOrEmpty(line))
            return new KillHostMessage();

        return new AnswerHostMessage
        {
            Name = text.Name,
            Value = line,
        };
    }

    private void HandleOpenUrl(CurrentPlugin plugin, Span<ExtismVal> inputs, Span<ExtismVal> outputs)
    {
        string url = null;
        try
        {
            url = plugin.ReadString(new nint(inputs[0].v.ptr));
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                throw new ArgumentException("only http/https URLs are allowed");
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            WriteMessage($"[plugin] opened browser: {url}");
        }
        catch (Exception ex)
        {
            WriteMessage($"[plugin] could not open browser ({ex.Message}). URL: {url ?? "<unknown>"}");
        }

        WriteEmptyOutput(plugin, outputs);
    }

    private void HandlePrintMsg(CurrentPlugin plugin, Span<ExtismVal> inputs, Span<ExtismVal> outputs)
    {
        // `print_msg` is the plugin's stdout equivalent - fires synchronously
        // during the wasm call so progress bars and live status output render
        // immediately, unlike `info!()` logs which are batched by Extism and
        // only delivered when DrainCustomLogs runs. Write raw to Console
        // without appending a newline; the plugin includes \n itself when it
        // wants one (the pocket-plugin sample does `format!("{msg}\n")` for
        // its `println` helper).
        try
        {
            var msg = plugin.ReadString(new nint(inputs[0].v.ptr));
            if (!string.IsNullOrEmpty(msg))
                OutputHandler(msg);
        }
        catch (Exception ex)
        {
            WriteMessage($"[plugin] print_msg failed: {ex.Message}");
        }

        WriteEmptyOutput(plugin, outputs);
    }

    private static void WriteEmptyOutput(CurrentPlugin plugin, Span<ExtismVal> outputs)
    {
        // pocket-plugin's demo_host registers host functions with `[PTR], [PTR]`
        // (matching input and output ptr), even though the Rust signatures return
        // `()`. The plugin's host_fn macro ignores the output, so write any valid
        // pointer to keep the ABI happy.
        if (outputs.Length > 0)
        {
            outputs[0].t = ExtismValType.PTR;
            outputs[0].v.ptr = plugin.WriteString(string.Empty);
        }
    }
}
