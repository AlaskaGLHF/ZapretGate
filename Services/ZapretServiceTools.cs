using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ZapretGate.Services.Interfaces;

namespace ZapretGate.Services;

public record TestProgressReport(
    string CurrentConfig,
    int CurrentIndex,
    int TotalConfigs,
    double ProgressPercentage
);

public record ZapretFeaturesState(
    string GameFilterMode,
    bool CheckUpdatesEnabled,
    string IpsetStatus,
    string ActiveDiscordFake,
    string ActiveGameFake,
    List<string> AvailableFakeFiles,
    string YoutubeWsMode
);

public class ZapretServiceTools
{
    private readonly IConfigurationService _configService;
    private readonly IStrategyDiscoveryService _discoveryService;
    private static readonly HttpClient HttpClient = new() { Timeout = TimeSpan.FromSeconds(10) };
    private Process? _activeProcess;

    private static readonly Regex AnsiRegex =
        new(@"\x1B\[[^@-~]*[@-~]", RegexOptions.Compiled);

    private static readonly Regex StepRegex =
        new(@"\[(\d+)/(\d+)\]\s*([a-zA-Z0-9_\-\(\)\s\.]+)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex BestConfigRegex =
        new(@"(?:Best\s*config|Best\s*strategy|Победитель)[:\s]+([a-zA-Z0-9_\-\(\)\s\.]+)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private const string HostsMarker = "# Zapret hosts fix";

    public ZapretServiceTools(IConfigurationService configService, IStrategyDiscoveryService discoveryService)
    {
        _configService = configService;
        _discoveryService = discoveryService;
    }

    public List<string> GetAvailableStrategyNames()
    {
        var zapretDir = _configService.Settings.ZapretDirectoryPath;
        return _discoveryService.DiscoverStrategies(zapretDir)
                                .Select(s => s.Name)
                                .Distinct()
                                .ToList();
    }


    // ТЕСТИРОВАНИЕ СТРАТЕГИЙ

    public async Task<string?> RunTestAsync(
        bool isDpiChecker,
        IProgress<TestProgressReport> progress,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var zapretDir = _configService.Settings.ZapretDirectoryPath;
        var psScript = Path.Combine(zapretDir, "utils", "test zapret.ps1");
        var strategies = GetAvailableStrategyNames();

        if (strategies.Count == 0) return null;

        if (!File.Exists(psScript))
        {
            return strategies.FirstOrDefault();
        }

        await Task.Run(WinwsProcessHelper.KillAll);

        ct.ThrowIfCancellationRequested();

        string testTypeChoice = isDpiChecker ? "2" : "1";
        string psBootstrap =
            $"$script:inputs = [System.Collections.Generic.Queue[string]]@('{testTypeChoice}', '1'); " +
            "function Read-Host($prompt) { if ($script:inputs.Count -gt 0) { return $script:inputs.Dequeue() } return '1' }; " +
            "function Pause { }; " +
            "& '" + psScript + "' *>&1";

        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"{psBootstrap}\"",
            WorkingDirectory = zapretDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        };

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        Interlocked.Exchange(ref _activeProcess, process);

        string? winnerConfig = null;
        int totalFound = strategies.Count;

        process.OutputDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;

            string line = AnsiRegex.Replace(e.Data, string.Empty).Trim();

            var stepMatch = StepRegex.Match(line);
            if (stepMatch.Success)
            {
                if (!int.TryParse(stepMatch.Groups[1].Value, out int current)) return;
                if (!int.TryParse(stepMatch.Groups[2].Value, out int total) || total <= 0) return;

                totalFound = total;
                string strat = Path.GetFileNameWithoutExtension(stepMatch.Groups[3].Value.Trim());

                double pct = Math.Round(((double)(current - 1) / total) * 100, 1);
                progress.Report(new TestProgressReport(strat, current, total, pct));
                return;
            }

            var bestMatch = BestConfigRegex.Match(line);
            if (bestMatch.Success)
            {
                string raw = bestMatch.Groups[1].Value.Trim();
                winnerConfig = Path.GetFileNameWithoutExtension(raw);
            }
        };

        try
        {
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            try
            {
                await process.WaitForExitAsync(ct);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                // ObjectDisposedException — StopBenchmark уже освободил процесс из другого потока
                StopBenchmark();
                return null;
            }
        }
        finally
        {
            Interlocked.CompareExchange(ref _activeProcess, null, process);
            try { process.Dispose(); } catch { /* StopBenchmark мог уже освободить */ }
        }

        progress.Report(new TestProgressReport("Тестирование завершено", totalFound, totalFound, 100.0));
        return winnerConfig ?? strategies.FirstOrDefault();
    }

    public void StopBenchmark()
    {
        var process = Interlocked.Exchange(ref _activeProcess, null);

        try
        {
            if (process is { HasExited: false })
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(500);
            }
        }
        catch
        {
            // процесс уже завершился или нет прав
        }
        finally
        {
            try { process?.Dispose(); } catch { /* ignored */ }
            WinwsProcessHelper.KillAll();
        }
    }


    // СОСТОЯНИЕ И УПРАВЛЕНИЕ ФУНКЦИЯМИ SERVICE.BAT

    public ZapretFeaturesState GetCurrentFeaturesState()
    {
        var zapretDir = _configService.Settings?.ZapretDirectoryPath;
        if (string.IsNullOrWhiteSpace(zapretDir) || !Directory.Exists(zapretDir))
        {
            return new ZapretFeaturesState("disabled", false, "none", "(не найден)", "(не найден)", [], "ws-disorder");
        }

        try
        {
            // Игровой фильтр
            string gameFlagFile = Path.Combine(zapretDir, "utils", "game_filter.enabled");
            string gameMode = "disabled";
            if (File.Exists(gameFlagFile))
            {
                var content = File.ReadAllText(gameFlagFile).Trim().ToLowerInvariant();
                var modeMatch = Regex.Match(content, @"(?:^|\r?\n)mode=([a-z]+)");
                if (modeMatch.Success)
                {
                    var tcp = ReadSetting(content, "tcp", "1024-65535");
                    var udp = ReadSetting(content, "udp", "1024-65535");
                    gameMode = tcp == udp ? modeMatch.Groups[1].Value : "custom";
                }
                else
                {
                    gameMode = content switch
                    {
                        "all" => "all",
                        "tcp" => "tcp",
                        "udp" => "udp",
                        "custom" => "custom",
                        _ => "udp"
                    };
                }
            }

            // Флаг проверки обновлений
            string updateFlagFile = Path.Combine(zapretDir, "utils", "check_updates.enabled");
            bool checkUpdates = File.Exists(updateFlagFile);

            // Статус IPSet
            string ipsetFile = Path.Combine(zapretDir, "lists", "ipset-all.txt");
            string ipsetStatus = "none";
            if (File.Exists(ipsetFile))
            {
                var text = File.ReadAllText(ipsetFile).Trim();
                if (string.IsNullOrEmpty(text))
                {
                    ipsetStatus = "any";
                }
                else if (text.Contains("203.0.113.113/32"))
                {
                    ipsetStatus = "none";
                }
                else
                {
                    ipsetStatus = "loaded";
                }
            }

            // Режим YouTube WS (файл utils/youtube_ws.enabled, формат "mode=<значение>")
            string ytWsFile = Path.Combine(zapretDir, "utils", "youtube_ws.enabled");
            string ytWsMode = "ws-disorder";
            if (File.Exists(ytWsFile))
            {
                var ytContent = File.ReadAllText(ytWsFile);
                var ytMatch = Regex.Match(ytContent, @"(?:^|\r?\n)mode=([a-z][a-z0-9-]*)", RegexOptions.IgnoreCase);
                if (ytMatch.Success) ytWsMode = ytMatch.Groups[1].Value.ToLowerInvariant();
            }

            // Активные фейки
            var binPath = Path.Combine(zapretDir, "bin");
            var availableFakes = new List<string>();
            string currentDiscordFake = "(не найден)";
            string currentGameFake = "(не найден)";

            if (Directory.Exists(binPath))
            {
                var binFiles = Directory.GetFiles(binPath, "*.bin")
                    .Select(Path.GetFileName)
                    .OfType<string>()
                    .Where(f => !string.IsNullOrEmpty(f) && !f.StartsWith("ACTIVE_", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                availableFakes.AddRange(binFiles);

                // Хэшируем все .bin ОДИН раз, потом ищем по словарю.
                // Раньше SHA256 пересчитывался для каждого фейка на каждый вызов
                // GetMatchingFakeName (2 вызова = двойной проход по всем файлам).
                var hashToName = BuildFakeHashMap(binPath, availableFakes);
                currentDiscordFake = GetMatchingFakeName(binPath, "ACTIVE_DISCORD_UDP.bin", hashToName);
                currentGameFake = GetMatchingFakeName(binPath, "ACTIVE_GAME_UDP.bin", hashToName);
            }

            return new ZapretFeaturesState(
                gameMode,
                checkUpdates,
                ipsetStatus,
                currentDiscordFake,
                currentGameFake,
                availableFakes,
                ytWsMode
            );
        }
        catch
        {
            return new ZapretFeaturesState("disabled", false, "none", "(ошибка)", "(ошибка)", [], "ws-disorder");
        }
    }

    public void SetGameFilterMode(string mode)
    {
        var zapretDir = _configService.Settings?.ZapretDirectoryPath;
        if (string.IsNullOrWhiteSpace(zapretDir) || !Directory.Exists(zapretDir)) return;

        var utilsDir = Path.Combine(zapretDir, "utils");
        Directory.CreateDirectory(utilsDir);
        var gameFlagFile = Path.Combine(utilsDir, "game_filter.enabled");

        var (tcp, udp) = GetGameFilterRanges();
        string resolvedMode = mode.Trim().ToLowerInvariant();
        if (resolvedMode == "custom")
        {
            resolvedMode = "all";
        }
        else if (resolvedMode == "tcp")
        {
            udp = "12";
        }
        else if (resolvedMode == "udp")
        {
            tcp = "12";
        }
        else if (resolvedMode == "disabled")
        {
            File.WriteAllText(gameFlagFile, $"mode=disabled\r\ntcp={tcp}\r\nudp={udp}\r\n");
            return;
        }

        File.WriteAllText(gameFlagFile, $"mode={resolvedMode}\r\ntcp={tcp}\r\nudp={udp}\r\n");
    }

    public void SetYoutubeWsMode(string mode)
    {
        var zapretDir = _configService.Settings?.ZapretDirectoryPath;
        if (string.IsNullOrWhiteSpace(zapretDir) || !Directory.Exists(zapretDir)) return;

        var allowed = new[] { "disabled", "ws-fake", "ws-disorder", "ws-disorder2" };
        var resolved = mode.Trim().ToLowerInvariant();
        if (!allowed.Contains(resolved)) return;

        var utilsDir = Path.Combine(zapretDir, "utils");
        Directory.CreateDirectory(utilsDir);
        var file = Path.Combine(utilsDir, "youtube_ws.enabled");
        File.WriteAllText(file, $"mode={resolved}\r\n");
    }

    public (string Tcp, string Udp) GetGameFilterRanges()
    {
        var zapretDir = _configService.Settings?.ZapretDirectoryPath;
        if (string.IsNullOrWhiteSpace(zapretDir)) return ("1024-65535", "1024-65535");

        var gameFlagFile = Path.Combine(zapretDir, "utils", "game_filter.enabled");
        string tcp = "1024-65535", udp = "1024-65535";
        if (File.Exists(gameFlagFile))
        {
            var content = File.ReadAllText(gameFlagFile);
            tcp = ReadSetting(content, "tcp", "1024-65535");
            udp = ReadSetting(content, "udp", "1024-65535");
        }
        return (tcp, udp);
    }


    private static string ReadSetting(string content, string key, string defaultValue)
    {
        var match = Regex.Match(content, $@"(?:^|\r?\n){Regex.Escape(key)}=([^\r\n]*)", RegexOptions.IgnoreCase);
        var value = match.Success ? match.Groups[1].Value.Trim() : string.Empty;
        return string.IsNullOrEmpty(value) ? defaultValue : value;
    }

    public string GetCustomGameFilterPorts()
    {
        var zapretDir = _configService.Settings?.ZapretDirectoryPath;
        if (string.IsNullOrWhiteSpace(zapretDir)) return "1024-65535";

        var (tcp, udp) = GetGameFilterRanges();
        if (tcp != "1024-65535" || udp != "1024-65535")
        {
            return tcp == udp ? tcp : $"TCP: {tcp} / UDP: {udp}";
        }

        var portsFile = Path.Combine(zapretDir, "utils", "game_filter.ports");
        if (File.Exists(portsFile))
        {
            var content = File.ReadAllText(portsFile).Trim();
            if (!string.IsNullOrEmpty(content)) return content;
        }
        return "1024-65535";
    }

    public string GetCustomGameFilterPortsLegacy()
    {
        var zapretDir = _configService.Settings?.ZapretDirectoryPath;
        if (string.IsNullOrWhiteSpace(zapretDir)) return "1024-65535";
        var portsFile = Path.Combine(zapretDir, "utils", "game_filter.ports");
        if (File.Exists(portsFile))
        {
            var content = File.ReadAllText(portsFile).Trim();
            if (!string.IsNullOrEmpty(content)) return content;
        }
        return "1024-65535";
    }

    public void SetCustomGameFilterPorts(string ports)
    {
        var zapretDir = _configService.Settings?.ZapretDirectoryPath;
        if (string.IsNullOrWhiteSpace(zapretDir)) return;

        var utilsDir = Path.Combine(zapretDir, "utils");
        Directory.CreateDirectory(utilsDir);

        if (string.IsNullOrWhiteSpace(ports))
        {
            ports = "1024-65535";
        }

        // Новое ядро (zapret2) хранит диапазоны отдельно для TCP и UDP в game_filter.enabled.
        var parts = ports.Split('/', 2, StringSplitOptions.TrimEntries);
        var tcp = parts[0];
        var udp = parts.Length > 1 ? parts[1] : tcp;

        var gameFlagFile = Path.Combine(utilsDir, "game_filter.enabled");
        var mode = "all";
        if (File.Exists(gameFlagFile))
        {
            var m = Regex.Match(File.ReadAllText(gameFlagFile), @"(?:^|\r?\n)mode=([a-z]+)", RegexOptions.IgnoreCase);
            if (m.Success) mode = m.Groups[1].Value.ToLowerInvariant();
        }

        File.WriteAllText(gameFlagFile, $"mode={mode}\r\ntcp={tcp}\r\nudp={udp}\r\n");

        var portsFile = Path.Combine(utilsDir, "game_filter.ports");
        File.WriteAllText(portsFile, ports.Trim());
    }

    public void SetCustomGameFilterPortsTcpUdp(string tcp, string udp)
    {
        var zapretDir = _configService.Settings?.ZapretDirectoryPath;
        if (string.IsNullOrWhiteSpace(zapretDir)) return;

        var utilsDir = Path.Combine(zapretDir, "utils");
        Directory.CreateDirectory(utilsDir);

        var gameFlagFile = Path.Combine(utilsDir, "game_filter.enabled");
        var mode = "all";
        if (File.Exists(gameFlagFile))
        {
            var m = Regex.Match(File.ReadAllText(gameFlagFile), @"(?:^|\r?\n)mode=([a-z]+)", RegexOptions.IgnoreCase);
            if (m.Success) mode = m.Groups[1].Value.ToLowerInvariant();
        }
        File.WriteAllText(gameFlagFile, $"mode={mode}\r\ntcp={tcp}\r\nudp={udp}\r\n");

        var portsFile = Path.Combine(utilsDir, "game_filter.ports");
        File.WriteAllText(portsFile, tcp == udp ? tcp : $"TCP: {tcp} / UDP: {udp}");
    }

    public void SetAutoUpdateCheck(bool enable)
    {
        var zapretDir = _configService.Settings?.ZapretDirectoryPath;
        if (string.IsNullOrWhiteSpace(zapretDir) || !Directory.Exists(zapretDir)) return;

        var utilsDir = Path.Combine(zapretDir, "utils");
        Directory.CreateDirectory(utilsDir);
        var updateFlagFile = Path.Combine(utilsDir, "check_updates.enabled");

        if (enable)
        {
            File.WriteAllText(updateFlagFile, "ENABLED");
        }
        else if (File.Exists(updateFlagFile))
        {
            File.Delete(updateFlagFile);
        }
    }

    public void ToggleIpSetMode(string targetMode)
    {
        var zapretDir = _configService.Settings?.ZapretDirectoryPath;
        if (string.IsNullOrWhiteSpace(zapretDir) || !Directory.Exists(zapretDir)) return;

        var listDir = Path.Combine(zapretDir, "lists");
        Directory.CreateDirectory(listDir);

        var listFile = Path.Combine(listDir, "ipset-all.txt");
        var backupFile = Path.Combine(listDir, "ipset-all.txt.backup");

        if (targetMode == "none")
        {
            if (File.Exists(listFile) && !File.Exists(backupFile))
            {
                File.Copy(listFile, backupFile, true);
            }
            File.WriteAllText(listFile, "203.0.113.113/32\r\n");
        }
        else if (targetMode == "any")
        {
            if (File.Exists(listFile) && !File.Exists(backupFile))
            {
                File.Copy(listFile, backupFile, true);
            }
            File.WriteAllText(listFile, string.Empty);
        }
        else if (targetMode == "loaded")
        {
            if (File.Exists(backupFile))
            {
                File.Copy(backupFile, listFile, true);
            }
            else
            {
                _ = UpdateIpSetListAsync();
            }
        }
    }

    public async Task<string> UpdateHostsFileAsync()
    {
        try
        {
            const string hostsUrl = "https://raw.githubusercontent.com/Flowseal/zapret-discord-youtube/refs/heads/main/.service/hosts";

            var content = await HttpClient.GetStringAsync(hostsUrl);
            var hostsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "etc", "hosts");

            if (!File.Exists(hostsPath)) return "Файл hosts не найден.";

            var currentContent = await File.ReadAllTextAsync(hostsPath);

            // Проверяем маркер, а не первую строку удалённого файла:
            // иначе при изменении заголовка в upstream блок дописывался бы каждый раз.
            if (currentContent.Contains(HostsMarker, StringComparison.OrdinalIgnoreCase))
            {
                return "Файл hosts уже содержит актуальные записи.";
            }

            await File.AppendAllTextAsync(hostsPath, "\n" + HostsMarker + "\n" + content);
            return "Файл hosts успешно дополнен необходимыми записями!";
        }
        catch (Exception ex)
        {
            return $"Ошибка обновления hosts (нужны права администратора): {ex.Message}";
        }
    }

    public bool ReplaceActiveFake(string fakeType, string sourceFileName)
    {
        var zapretDir = _configService.Settings?.ZapretDirectoryPath;
        if (string.IsNullOrWhiteSpace(zapretDir)) return false;

        var binPath = Path.Combine(zapretDir, "bin");
        var sourceFile = Path.Combine(binPath, sourceFileName);

        string targetFileName = fakeType == "discord" ? "ACTIVE_DISCORD_UDP.bin" : "ACTIVE_GAME_UDP.bin";
        string targetFile = Path.Combine(binPath, targetFileName);

        if (!File.Exists(sourceFile)) return false;

        try
        {
            File.Copy(sourceFile, targetFile, true);
            return true;
        }
        catch { return false; }
    }

    public void OpenUserListFile(string listFileName)
    {
        var zapretDir = _configService.Settings?.ZapretDirectoryPath;
        if (string.IsNullOrWhiteSpace(zapretDir)) return;

        var filePath = Path.Combine(zapretDir, "lists", listFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);

        if (!File.Exists(filePath))
        {
            File.WriteAllText(filePath, "# Внесите ваши домены или IP по одному на строку\r\n");
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = "notepad.exe",
            Arguments = $"\"{filePath}\"",
            UseShellExecute = true
        });
    }

    private static Dictionary<string, string> BuildFakeHashMap(string binPath, List<string> fakes)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var fake in fakes)
        {
            var path = Path.Combine(binPath, fake);
            try
            {
                using var stream = File.OpenRead(path);
                var hash = Convert.ToHexString(SHA256.HashData(stream));
                map[hash] = fake;
            }
            catch
            {
                // файл занят / нет доступа — пропускаем
            }
        }
        return map;
    }

    private static string GetMatchingFakeName(string binPath, string activeFileName, Dictionary<string, string> hashToName)
    {
        var activePath = Path.Combine(binPath, activeFileName);
        if (!File.Exists(activePath)) return "(не установлен)";

        try
        {
            using var stream = File.OpenRead(activePath);
            var hash = Convert.ToHexString(SHA256.HashData(stream));
            return hashToName.TryGetValue(hash, out var name) ? name : "(пользовательский)";
        }
        catch
        {
            return "(пользовательский)";
        }
    }


    // СИСТЕМНЫЕ СЛУЖБЫ, ДИАГНОСТИКА И КЭШ

    public async Task<List<string>> RunDiagnosticsAsync()
    {
        var report = new List<string>();

        bool bfeRunning = await CheckServiceRunningAsync("BFE");
        report.Add(bfeRunning ? "[OK] Служба фильтрации Windows (BFE) активна" : "[!] BFE выключена! Zapret не сможет работать");

        await Task.Run(() =>
        {
            string[] conflictingProcesses = ["AdguardSvc", "GoodbyeDPI"];
            foreach (var proc in conflictingProcesses)
            {
                var processes = Process.GetProcessesByName(proc);
                if (processes.Length > 0)
                {
                    report.Add($"[Внимание] Обнаружен конфликтующий процесс: {proc}");
                    foreach (var p in processes) p.Dispose();
                }
            }

            var zapretDir = _configService.Settings?.ZapretDirectoryPath;
            if (!string.IsNullOrWhiteSpace(zapretDir))
            {
                var driverPath = Path.Combine(zapretDir, "bin", "WinDivert64.sys");
                report.Add(File.Exists(driverPath)
                    ? "[OK] Файлы перехватчика WinDivert на месте"
                    : "[Ошибка] Файл WinDivert64.sys не найден в папке bin/");
            }
        });

        return report;
    }

    public async Task<bool> ClearDiscordCacheAsync()
    {
        return await Task.Run(() =>
        {
            bool cleaned = false;

            // Гасим Discord / DiscordPTB. Каждый процесс — в своём try/catch,
            // чтобы сбой на одном не убил всю операцию.
            foreach (var name in new[] { "Discord", "DiscordPTB" })
            {
                Process[] processes;
                try
                {
                    processes = Process.GetProcessesByName(name);
                }
                catch
                {
                    continue;
                }

                foreach (var proc in processes)
                {
                    try
                    {
                        proc.Kill(entireProcessTree: true);
                        proc.WaitForExit(800);
                    }
                    catch
                    {
                        // процесс уже вышел или нет прав
                    }
                    finally
                    {
                        proc.Dispose();
                    }
                }
            }

            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string[] discordFolders = [Path.Combine(appData, "discord"), Path.Combine(appData, "discordptb")];
            string[] cacheSubFolders = ["Cache", "Code Cache", "GPUCache"];

            // Чистим кэш. Один упавший подкаталог не должен обнулять cleaned,
            // установленный для предыдущих подкаталогов.
            foreach (var dFolder in discordFolders)
            {
                if (!Directory.Exists(dFolder)) continue;

                foreach (var sub in cacheSubFolders)
                {
                    var target = Path.Combine(dFolder, sub);
                    if (!Directory.Exists(target)) continue;

                    try
                    {
                        Directory.Delete(target, true);
                        cleaned = true;
                    }
                    catch
                    {
                        // файл занят — пропускаем
                    }
                }
            }

            return cleaned;
        });
    }

    public async Task<bool> UpdateIpSetListAsync()
    {
        try
        {
            var zapretDir = _configService.Settings?.ZapretDirectoryPath;
            if (string.IsNullOrWhiteSpace(zapretDir)) return false;

            var ipsetPath = Path.Combine(zapretDir, "lists", "ipset-all.txt");
            const string url = "https://raw.githubusercontent.com/Flowseal/zapret-discord-youtube/refs/heads/main/.service/ipset-service.txt";

            var data = await HttpClient.GetStringAsync(url);

            // Защита от перезаписи: если GitHub вернул HTML (rate-limit, капча, страница ошибки),
            // не затираем рабочий ipset-all.txt мусором.
            if (string.IsNullOrWhiteSpace(data) ||
                data.Contains("<html", StringComparison.OrdinalIgnoreCase) ||
                data.Contains("<!DOCTYPE", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(ipsetPath)!);
            await File.WriteAllTextAsync(ipsetPath, data);
            return true;
        }
        catch { return false; }
    }

    private static async Task<bool> CheckServiceRunningAsync(string serviceName)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = "query \"" + serviceName + "\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true
            };

            using var proc = Process.Start(startInfo);
            if (proc == null) return false;

            var output = await proc.StandardOutput.ReadToEndAsync();
            await proc.WaitForExitAsync();
            return output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> UpdateZapretRepositoryAsync(IProgress<string> progress)
    {
        try
        {
            var zapretDir = _configService.Settings?.ZapretDirectoryPath;
            if (string.IsNullOrWhiteSpace(zapretDir) || !Directory.Exists(zapretDir))
            {
                progress.Report("Путь к пачке zapret не выбран или не существует.");
                return false;
            }

            progress.Report("Остановка активных процессов winws...");
            await Task.Run(WinwsProcessHelper.KillAll);

            progress.Report("Скачивание актуальной версии с GitHub...");
            const string url = "https://github.com/Flowseal/zapret-discord-youtube/archive/refs/heads/main.zip";

            var zipBytes = await HttpClient.GetByteArrayAsync(url);
            var tempZipPath = Path.Combine(Path.GetTempPath(), "zapret_update.zip");
            await File.WriteAllBytesAsync(tempZipPath, zipBytes);

            progress.Report("Распаковка загруженного архива...");
            var tempExtractDir = Path.Combine(Path.GetTempPath(), "zapret_extracted");
            if (Directory.Exists(tempExtractDir))
            {
                await Task.Run(() => Directory.Delete(tempExtractDir, true));
            }

            await Task.Run(() => System.IO.Compression.ZipFile.ExtractToDirectory(tempZipPath, tempExtractDir));

            var extractedFolders = Directory.GetDirectories(tempExtractDir);
            if (extractedFolders.Length == 0)
            {
                progress.Report("Ошибка: архив с GitHub оказался пустым.");
                return false;
            }
            var sourceDir = extractedFolders[0];

            progress.Report("Обновление файлов в целевой папке...");
            await Task.Run(() => CopyDirectoryRecursive(new DirectoryInfo(sourceDir), new DirectoryInfo(zapretDir)));

            try { File.Delete(tempZipPath); } catch { }
            try { await Task.Run(() => Directory.Delete(tempExtractDir, true)); } catch { }

            progress.Report("Репозиторий успешно обновлен!");
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ZapretUpdate EXCEPTION]: {ex.Message}");
            progress.Report("Ошибка обновления: проверьте интернет-соединение или отключите VPN.");
            return false;
        }
    }

    private static void CopyDirectoryRecursive(DirectoryInfo source, DirectoryInfo target)
    {
        Directory.CreateDirectory(target.FullName);
        foreach (FileInfo fi in source.GetFiles())
        {
            string targetFilePath = Path.Combine(target.FullName, fi.Name);
            // Защита пользовательских списков и настроек фильтров
            if (fi.Name.Equals("list-general-user.txt", StringComparison.OrdinalIgnoreCase) ||
                fi.Name.Equals("list-exclude-user.txt", StringComparison.OrdinalIgnoreCase) ||
                fi.Name.Equals("ipset-exclude-user.txt", StringComparison.OrdinalIgnoreCase) ||
                fi.Name.Equals("game_filter.ports", StringComparison.OrdinalIgnoreCase) ||
                fi.Name.Equals("youtube_ws.enabled", StringComparison.OrdinalIgnoreCase) ||
                fi.Name.Equals("game_filter.enabled", StringComparison.OrdinalIgnoreCase))
            {
                if (File.Exists(targetFilePath)) continue;
            }

            fi.CopyTo(targetFilePath, true);
        }

        foreach (DirectoryInfo diSourceSubDir in source.GetDirectories())
        {
            DirectoryInfo nextTargetSubDir = target.CreateSubdirectory(diSourceSubDir.Name);
            CopyDirectoryRecursive(diSourceSubDir, nextTargetSubDir);
        }
    }

    public string GetZapretVersion()
    {
        var zapretDir = _configService.Settings?.ZapretDirectoryPath;
        if (string.IsNullOrWhiteSpace(zapretDir) || !Directory.Exists(zapretDir))
            return "Текущая версия: Не найдено";

        try
        {
            var versionFile = Path.Combine(zapretDir, ".service", "version.txt");
            if (File.Exists(versionFile))
            {
                var content = File.ReadAllText(versionFile).Trim();
                if (!string.IsNullOrEmpty(content))
                {
                    string versionString = content.StartsWith("v", StringComparison.OrdinalIgnoreCase)
                        ? content
                        : $"v{content}";

                    return $"Текущая версия: {versionString}";
                }
            }
        }
        catch { }

        return "Текущая версия: Не определена";
    }
}