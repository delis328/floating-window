using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace FloatingTxtReader;

public partial class MainWindow : Window
{
    private const int WheelDeltaPerLine = 120;
    private const int WmHotkey = 0x0312;
    private const uint ModNoRepeat = 0x4000;
    private static readonly Regex ChapterHeadingPattern = new(
        @"^\s*(?:(?:\u7B2C\s*)?(?:[0-9\uFF10-\uFF19]+|[\u96F6\u3007\u4E00\u4E8C\u4E09\u56DB\u4E94\u516D\u4E03\u516B\u4E5D\u5341\u767E\u5343\u4E07\u4EBF\u4E24]+)\s*\u5377\s*)?(?:\u7B2C\s*)?(?:[0-9\uFF10-\uFF19]+|[\u96F6\u3007\u4E00\u4E8C\u4E09\u56DB\u4E94\u516D\u4E03\u516B\u4E5D\u5341\u767E\u5343\u4E07\u4EBF\u4E24]+)\s*(?:\u7AE0|\u8BDD)(?=\s|$|[\uFF1A:\u3001.\uFF0E])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Uri LatestReleaseUri = new("https://api.github.com/repos/delis328/floating-window/releases/latest");
    private static readonly HttpClient UpdateClient = CreateUpdateClient();
    private bool _updateInProgress;
    private readonly AppState _state;
    private readonly SettingsWriter _settingsWriter;
    private readonly DispatcherTimer _saveTimer;
    private readonly DispatcherTimer _scrollTimer;
    private readonly Forms.NotifyIcon _trayIcon;
    private readonly TrayMenu _trayMenu = new();
    private readonly DispatcherTimer _fastForwardTimer;
    private readonly Stopwatch _fastForwardWatch = new();
    private readonly HashSet<int> _registeredHotkeys = [];
    private TimeSpan _lastFastForwardStep;
    private List<string> _lines = [];
    private ReadingDocument? _document;
    private BlankLinePreviewWindow? _blankLinePreview;
    private List<(int Line, string Title)> _chapters = [];
    private bool _isExiting;
    private SettingsWindow? _settingsWindow;
    private HotkeySettingsWindow? _hotkeySettingsWindow;
    private ChapterListWindow? _chapterListWindow;
    private int _wheelRemainder;
    private int _pendingScrollLines;
    private IntPtr _windowHandle;
    private uint _fastForwardModifiers;
    private uint _fastForwardKey;

    public MainWindow(AppState state) : this(state, SettingsStore.Writer) { }

    internal MainWindow(AppState state, SettingsWriter settingsWriter)
    {
        _state = state;
        _settingsWriter = settingsWriter;
        _state.VisibleLines = Math.Clamp(_state.VisibleLines, 1, 30);
        _state.CharactersPerLine = Math.Clamp(_state.CharactersPerLine, 1, 500);
        _state.FastForwardLinesPerSecond = Math.Clamp(_state.FastForwardLinesPerSecond, 1, AppState.MaxFastForwardLinesPerSecond);
        _state.WindowWidth = Math.Max(_state.WindowWidth, 80);
        _state.WindowHeight = Math.Max(_state.WindowHeight, 56);
        if (!string.IsNullOrWhiteSpace(_state.CloseHotkey) && !Hotkeys.TryParse(_state.CloseHotkey, out _, out _))
        {
            _state.CloseHotkey = AppState.DefaultCloseHotkey;
        }
        InitializeComponent();
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        SourceInitialized += Window_SourceInitialized;

        Left = state.WindowLeft;
        Top = state.WindowTop;
        Width = state.WindowWidth;
        Height = state.WindowHeight;
        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _saveTimer.Tick += SavePendingState;
        _scrollTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(15) };
        _scrollTimer.Tick += (_, _) => FlushPendingScroll();
        _fastForwardTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(16) };
        _fastForwardTimer.Tick += (_, _) => FastForwardTick(IsFastForwardKeyHeld());
        _trayIcon = CreateTrayIcon();

        ApplyAppearance();
        Loaded += LoadStartupFile;
    }

    private Forms.NotifyIcon CreateTrayIcon()
    {
        var tray = new Forms.NotifyIcon
        {
            Icon = LoadApplicationIcon(),
            Text = "TXT \u60AC\u6D6E\u9605\u8BFB\u5668",
            Visible = true,
        };
        _trayMenu.PlacementTarget = this;
        _trayMenu.FileItem.Click += (_, _) => RunTrayAction(ChooseFile);
        _trayMenu.ChapterListItem.Click += (_, _) => RunTrayAction(ShowChapterList);
        _trayMenu.LockItem.Click += (_, _) => RunTrayAction(ToggleLock);
        _trayMenu.ResetPositionItem.Click += (_, _) => RunTrayAction(ResetWindowPosition);
        _trayMenu.ReadingSettingsItem.Click += (_, _) => RunTrayAction(ShowSettings);
        _trayMenu.HotkeySettingsItem.Click += (_, _) => RunTrayAction(ShowHotkeySettings);
        _trayMenu.UpdateItem.Click += (_, _) => RunTrayAction(CheckForUpdates);
        _trayMenu.ExitItem.Click += (_, _) => RunTrayAction(ExitApplication);
        _trayMenu.PreviousChapterButton.Click += (_, _) => JumpFromTray(-1);
        _trayMenu.NextChapterButton.Click += (_, _) => JumpFromTray(1);
        tray.MouseUp += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Right)
            {
                try
                {
                    _trayMenu.Close();
                    BuildTrayMenu(_trayMenu);
                    _trayMenu.OpenFromTray();
                }
                catch (Exception ex)
                {
                    _trayMenu.Close();
                    Debug.WriteLine($"Unable to open tray menu: {ex}");
                }
            }
        };
        tray.DoubleClick += (_, _) => ShowSettings();
        return tray;
    }

    private static HttpClient CreateUpdateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("FloatingTxtReader-update-check");
        return client;
    }

    private async void CheckForUpdates()
    {
        if (_updateInProgress) return;
        _updateInProgress = true;
        _trayMenu.UpdateItem.IsEnabled = false;
        _trayMenu.UpdateItem.Header = "检查更新中...";
        try
        {
            var release = await UpdateClient.GetFromJsonAsync<GitHubRelease>(LatestReleaseUri)
                ?? throw new InvalidDataException("GitHub 返回了空的 Release 数据。");
            if (!Version.TryParse(release.TagName.TrimStart('v', 'V'), out var latestVersion))
                throw new InvalidDataException($"无法识别 Release 版本：{release.TagName}");

            var currentVersion = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0);
            if (latestVersion <= currentVersion)
            {
                System.Windows.MessageBox.Show(this, $"当前已经是最新版本 v{currentVersion.ToString(3)}。",
                    "检查更新", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var asset = SelectReleaseAsset(release.Assets);
            if (asset is null)
            {
                var openPage = System.Windows.MessageBox.Show(this,
                    $"发现新版本 v{latestVersion.ToString(3)}，但没有找到 Windows x64 发包，是否打开 Release 页面？",
                    "发现新版本", MessageBoxButton.YesNo, MessageBoxImage.Information);
                if (openPage == MessageBoxResult.Yes) OpenExternalUrl(release.HtmlUrl);
                return;
            }

            var download = System.Windows.MessageBox.Show(this,
                $"发现新版本 v{latestVersion.ToString(3)}。\n\n将下载：{asset.Name}\n下载完成后不会自动替换当前程序。是否继续？",
                "发现新版本", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (download != MessageBoxResult.Yes) return;

            _trayMenu.UpdateItem.Header = "下载更新中...";
            var path = await DownloadReleaseAsset(asset);
            var restart = System.Windows.MessageBox.Show(this,
                $"更新包已下载完成：\n{path}\n\n是否立即关闭当前程序、完成更新并自动重新打开？",
                "准备更新", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (restart == MessageBoxResult.Yes)
            {
                RestartWithUpdate(path);
            }
            else
            {
                OpenDownloadFolder(path);
                System.Windows.MessageBox.Show(this, "更新包已保留在下载目录，之后可以手动运行。",
                    "下载完成", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Unable to check or download update: {ex}");
            System.Windows.MessageBox.Show(this, $"更新失败：{ex.Message}",
                "检查更新", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _updateInProgress = false;
            if (!_isExiting)
            {
                _trayMenu.UpdateItem.IsEnabled = true;
                _trayMenu.UpdateItem.Header = "检查更新...";
            }
        }
    }

    private static GitHubAsset? SelectReleaseAsset(IReadOnlyList<GitHubAsset> assets)
    {
        return assets.FirstOrDefault(asset => asset.Name.Equals("FloatingTxtReader-win-x64-standalone.exe", StringComparison.OrdinalIgnoreCase))
            ?? assets.FirstOrDefault(asset => asset.Name.Equals("FloatingTxtReader-win-x64-framework-dependent.zip", StringComparison.OrdinalIgnoreCase))
            ?? assets.FirstOrDefault(asset => asset.Name.EndsWith("-standalone.exe", StringComparison.OrdinalIgnoreCase))
            ?? assets.FirstOrDefault(asset => asset.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<string> DownloadReleaseAsset(GitHubAsset asset)
    {
        if (!Uri.TryCreate(asset.BrowserDownloadUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException("Release 下载地址不是 HTTPS 地址。");

        var downloadDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        Directory.CreateDirectory(downloadDirectory);
        var fileName = Path.GetFileName(asset.Name);
        if (string.IsNullOrWhiteSpace(fileName)) throw new InvalidDataException("Release 文件名无效。");
        var path = Path.Combine(downloadDirectory, fileName);
        for (var suffix = 1; File.Exists(path); suffix++)
            path = Path.Combine(downloadDirectory, $"{Path.GetFileNameWithoutExtension(fileName)}-{suffix}{Path.GetExtension(fileName)}");

        using var response = await UpdateClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync();
        await using var destination = File.Create(path);
        await source.CopyToAsync(destination);
        return path;
    }

    private void RestartWithUpdate(string packagePath)
    {
        var targetExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(targetExe) ||
            !Path.GetExtension(targetExe).Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(targetExe).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("当前运行方式不支持自动替换，请从已发布的 FloatingTxtReader.exe 启动后再更新。");
        }

        var targetDirectory = Path.GetDirectoryName(targetExe)!;
        EnsureUpdateDirectoryWritable(targetDirectory);
        if (!TrySaveFinalState()) return;
        var scriptPath = Path.Combine(Path.GetTempPath(), $"FloatingTxtReader-update-{Guid.NewGuid():N}.ps1");
        File.WriteAllText(scriptPath, UpdateScript, new UTF8Encoding(false));
        var updater = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        updater.ArgumentList.Add("-NoProfile");
        updater.ArgumentList.Add("-NonInteractive");
        updater.ArgumentList.Add("-ExecutionPolicy");
        updater.ArgumentList.Add("Bypass");
        updater.ArgumentList.Add("-File");
        updater.ArgumentList.Add(scriptPath);
        updater.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        updater.ArgumentList.Add(packagePath);
        updater.ArgumentList.Add(targetExe);
        updater.ArgumentList.Add(targetDirectory);
        updater.ArgumentList.Add(scriptPath);
        if (Process.Start(updater) is null) throw new InvalidOperationException("无法启动更新助手。");
        ShutdownApplication();
    }

    private static void EnsureUpdateDirectoryWritable(string targetDirectory)
    {
        var probe = Path.Combine(targetDirectory, $".FloatingTxtReader-update-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(probe); } catch { }
            throw new InvalidOperationException("应用目录没有写入权限，请将程序放到可写目录后再更新。", ex);
        }
    }

    private bool TrySaveFinalState()
    {
        FlushPendingScroll();
        _scrollTimer.Stop();
        _saveTimer.Stop();
        StopFastForward();
        try
        {
            // Updating also waits for the final progress snapshot before closing.
            _settingsWriter.SaveAsync(_state).GetAwaiter().GetResult();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Windows.MessageBox.Show(this, $"无法保存阅读进度，应用尚未退出，请稍后重试。\n{ex.Message}",
                "保存失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private void ShutdownApplication()
    {
        _isExiting = true;
        UnregisterHotkeys();
        _trayMenu.Close();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        System.Windows.Application.Current.Shutdown();
    }

    private const string UpdateScript = """
param(
    [int]$ParentPid,
    [string]$PackagePath,
    [string]$TargetExe,
    [string]$TargetDirectory,
    [string]$ScriptPath
)
$ErrorActionPreference = 'Stop'

function Copy-WithRetry([string]$Source, [string]$Destination) {
    for ($attempt = 0; $attempt -lt 20; $attempt++) {
        try {
            Copy-Item -LiteralPath $Source -Destination $Destination -Force
            return
        }
        catch {
            if ($attempt -eq 19) { throw }
            Start-Sleep -Milliseconds 250
        }
    }
}

try {
    $parent = Get-Process -Id $ParentPid -ErrorAction SilentlyContinue
    if ($null -ne $parent) { Wait-Process -Id $ParentPid -Timeout 60 }
    Start-Sleep -Milliseconds 300
    New-Item -ItemType Directory -Path $TargetDirectory -Force | Out-Null

    if ($PackagePath -match '\.zip$') {
        $extractDirectory = Join-Path $env:TEMP ("FloatingTxtReader-update-" + [guid]::NewGuid().ToString('N'))
        Expand-Archive -LiteralPath $PackagePath -DestinationPath $extractDirectory -Force
        $updatedExe = Get-ChildItem -LiteralPath $extractDirectory -Filter 'FloatingTxtReader.exe' -File -Recurse | Select-Object -First 1
        if ($null -eq $updatedExe) { throw '更新 ZIP 中没有找到 FloatingTxtReader.exe。' }
        $sourceDirectory = $updatedExe.Directory.FullName
        Get-ChildItem -LiteralPath $sourceDirectory -File -Recurse | ForEach-Object {
            $relativePath = $_.FullName.Substring($sourceDirectory.Length).TrimStart('\')
            $destination = Join-Path $TargetDirectory $relativePath
            $destinationDirectory = Split-Path -Parent $destination
            New-Item -ItemType Directory -Path $destinationDirectory -Force | Out-Null
            Copy-WithRetry $_.FullName $destination
        }
        Remove-Item -LiteralPath $extractDirectory -Recurse -Force -ErrorAction SilentlyContinue
    }
    else {
        Copy-WithRetry $PackagePath $TargetExe
    }

    Start-Process -FilePath $TargetExe -WorkingDirectory $TargetDirectory
    Remove-Item -LiteralPath $PackagePath -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $ScriptPath -Force -ErrorAction SilentlyContinue
}
catch {
    $logPath = [System.IO.Path]::ChangeExtension($ScriptPath, '.log')
    [System.IO.File]::WriteAllText($logPath, ($_ | Out-String))
}
""";

    private static void OpenDownloadFolder(string path)
    {
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
        {
            UseShellExecute = true,
        });
    }

    private static void OpenExternalUrl(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
    }

    private sealed class GitHubRelease
    {
        [JsonPropertyName("tag_name")]
        public string TagName { get; set; } = string.Empty;

        [JsonPropertyName("html_url")]
        public string HtmlUrl { get; set; } = string.Empty;

        [JsonPropertyName("assets")]
        public List<GitHubAsset> Assets { get; set; } = [];
    }

    private sealed class GitHubAsset
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("browser_download_url")]
        public string BrowserDownloadUrl { get; set; } = string.Empty;
    }
    private static System.Drawing.Icon LoadApplicationIcon()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(Environment.ProcessPath))
            {
                var icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath);
                if (icon is not null)
                {
                    return icon;
                }
            }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Fall back to the system icon when running outside the published exe.
        }

        return (System.Drawing.Icon)System.Drawing.SystemIcons.Application.Clone();
    }

    private void RunTrayAction(Action action)
    {
        _trayMenu.Close();
        if (_blankLinePreview is { IsVisible: true } && action != (Action)ExitApplication)
        {
            _blankLinePreview.Activate();
            return;
        }
        action();
    }

    private void JumpFromTray(int offset)
    {
        GoToChapterOffset(offset);
        UpdateTrayNavigation(_trayMenu);
    }

    private void UpdateTrayNavigation(TrayMenu menu)
    {
        menu.PreviousChapterButton.IsEnabled = FindPreviousChapterLine() >= 0;
        menu.NextChapterButton.IsEnabled = FindNextChapterLine() >= 0;
        menu.ChapterListItem.IsEnabled = _chapters.Count > 0;
    }

    private void BuildTrayMenu(TrayMenu menu)
    {
        StopFastForward();
        var fileName = Path.GetFileName(_state.FilePath);
        if (fileName is { Length: > 14 }) fileName = fileName[..7] + "…" + fileName[^6..];
        var currentFileLabel = string.IsNullOrWhiteSpace(_state.FilePath)
            ? "\u5F53\u524D TXT\uFF1A\u672A\u7ED1\u5B9A"
            : $"\u5F53\u524D TXT\uFF1A{fileName}";
        menu.FileItem.Header = currentFileLabel;
        menu.FileItem.ToolTip = string.IsNullOrWhiteSpace(_state.FilePath)
            ? "点击选择 TXT 文件"
            : _state.FilePath + "\n点击更换 TXT 文件";
        menu.LockItem.Header = _state.IsLocked ? "\u89E3\u9501\u7A97\u53E3" : "\u9501\u5B9A\u7A97\u53E3";
        UpdateTrayNavigation(menu);
    }

    private void ChooseFile()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Text files (*.txt)|*.txt|All files (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog() == true)
        {
            LoadFile(dialog.FileName);
        }
    }

    private void LoadStartupFile(object sender, RoutedEventArgs e)
    {
        Loaded -= LoadStartupFile;
        if (_document is null && !string.IsNullOrWhiteSpace(_state.FilePath) && File.Exists(_state.FilePath))
            LoadFile(_state.FilePath);
    }

    private void LoadFile(string filePath)
    {
        FlushPendingScroll();
        _scrollTimer.Stop();
        _wheelRemainder = 0;
        try
        {
            var content = ReadTextFile(filePath);
            var fullPath = Path.GetFullPath(filePath);
            var sameFile = string.Equals(_state.FilePath, filePath, StringComparison.OrdinalIgnoreCase);
            var choice = sameFile ? _state.CurrentFileRemoveBlankLines : null;
            var document = ReadingDocument.Create(content, _state.CharactersPerLine, choice == true);
            var sourceOffset = sameFile
                ? _state.CurrentSourceOffset ?? document.SourceOffset(_state.CurrentLine) : 0;
            if (choice is null)
            {
                choice = document.BlankLineCount > 0 && ConfirmBlankLineCleanup(fullPath, document);
                if (_isExiting) return;
                if (choice == true) document.RemoveBlankLines();
            }
            _state.CurrentFileRemoveBlankLines = choice;
            _state.FilePath = fullPath;
            _document = document;
            _lines = document.Lines;
            _state.CurrentLine = document.FindLine(sourceOffset);
            BuildChapterIndex();
            _chapterListWindow?.Close();
            _chapterListWindow = null;
            if (_state.CurrentLine == 0)
            {
                _state.CurrentLine = FindFirstContentLine();
            }
            GoToLine(_state.CurrentLine);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            ReaderText.Text = $"\u65E0\u6CD5\u8BFB\u53D6\u6587\u672C\u6587\u4EF6: {ex.Message}";
        }
    }

    private bool ConfirmBlankLineCleanup(string path, ReadingDocument document)
    {
        StopFastForward();
        var restoreHotkeys = _hotkeySettingsWindow is not { IsVisible: true };
        if (restoreHotkeys) UnregisterHotkeys();
        var preview = new BlankLinePreviewWindow(path, document);
        _blankLinePreview = preview;
        try
        {
            if (_windowHandle != IntPtr.Zero) preview.Owner = this;
            _trayMenu.ShowSettingsWindow(preview, modal: true);
            return preview.RemoveBlankLines;
        }
        finally
        {
            preview.Close();
            _blankLinePreview = null;
            if (restoreHotkeys && !_isExiting) RegisterHotkeys();
        }
    }

    private static string ReadTextFile(string path)
    {
        try
        {
            using var reader = new StreamReader(path, new UTF8Encoding(false, true), true);
            return reader.ReadToEnd();
        }
        catch (DecoderFallbackException)
        {
            return File.ReadAllText(path, Encoding.GetEncoding("GB18030"));
        }
    }

    private int FindFirstContentLine()
    {
        for (var index = 0; index < _lines.Count; index++)
        {
            if (!string.IsNullOrWhiteSpace(_lines[index]))
            {
                return index;
            }
        }
        return 0;
    }

    private void BuildChapterIndex()
    {
        _chapters = [];
        for (var index = 0; index < _lines.Count; index++)
        {
            var candidate = _lines[index].AsSpan().TrimStart('\uFEFF').TrimStart();
            if (ChapterHeadingPattern.IsMatch(candidate))
            {
                _chapters.Add((index, candidate.Trim().ToString()));
            }
        }
    }

    private int FindNextChapterLine()
    {
        var index = FindChapterIndex(_state.CurrentLine);
        if (index < _chapters.Count && _chapters[index].Line == _state.CurrentLine) index++;
        return index < _chapters.Count ? _chapters[index].Line : -1;
    }

    private int FindPreviousChapterLine() => FindPreviousChapterLineBefore(_state.CurrentLine);

    private void GoToChapterOffset(int chapterOffset)
    {
        if (_chapters.Count == 0 || chapterOffset == 0) return;
        var index = FindChapterIndex(_state.CurrentLine);
        if (chapterOffset < 0)
        {
            if (index == 0) return;
            index = Math.Max(0, index + chapterOffset);
        }
        else
        {
            if (index < _chapters.Count && _chapters[index].Line == _state.CurrentLine) index++;
            if (index == _chapters.Count) return;
            index += Math.Min(chapterOffset - 1, _chapters.Count - 1 - index);
        }

        var targetLine = _chapters[index].Line;
        if (targetLine != _state.CurrentLine)
        {
            GoToLine(targetLine);
        }
    }

    private int FindPreviousChapterLineBefore(int line)
    {
        var index = FindChapterIndex(line) - 1;
        return index >= 0 ? _chapters[index].Line : -1;
    }

    private int FindChapterIndex(int line)
    {
        var low = 0;
        var high = _chapters.Count;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (_chapters[middle].Line < line) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    private void RenderLines()
    {
        if (_lines.Count == 0)
        {
            ReaderText.Text = "\u8BF7\u4ECE\u6258\u76D8\u83DC\u5355\u9009\u62E9 TXT \u6587\u4EF6";
            return;
        }

        var maxLine = Math.Max(0, _lines.Count - Math.Max(1, _state.VisibleLines));
        _state.CurrentLine = Math.Clamp(_state.CurrentLine, 0, maxLine);
        if (_state.VisibleLines == 1)
        {
            ReaderText.Text = _lines[_state.CurrentLine];
            return;
        }

        ReaderText.Text = string.Join(Environment.NewLine, _lines.Skip(_state.CurrentLine).Take(_state.VisibleLines));
    }

    private void FitWindowToCharacters()
    {
        var characterCount = Math.Max(1, _state.CharactersPerLine);
        var typeface = new Typeface(
            ReaderText.FontFamily,
            ReaderText.FontStyle,
            ReaderText.FontWeight,
            ReaderText.FontStretch);
        var pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var cjkWidth = new FormattedText(
            "\u6C49",
            CultureInfo.CurrentUICulture,
            System.Windows.FlowDirection.LeftToRight,
            typeface,
            ReaderText.FontSize,
            System.Windows.Media.Brushes.Transparent,
            pixelsPerDip).WidthIncludingTrailingWhitespace;
        var latinWidth = new FormattedText(
            "W",
            CultureInfo.CurrentUICulture,
            System.Windows.FlowDirection.LeftToRight,
            typeface,
            ReaderText.FontSize,
            System.Windows.Media.Brushes.Transparent,
            pixelsPerDip).WidthIncludingTrailingWhitespace;
        var widthPerCharacter = Math.Max(cjkWidth, latinWidth);
        var requiredWidth = Math.Ceiling(
            widthPerCharacter * characterCount + Surface.Padding.Left + Surface.Padding.Right +
            Surface.BorderThickness.Left + Surface.BorderThickness.Right + 2);
        Width = Math.Max(80, requiredWidth);

        var handleHeight = DragHandleHitArea.Visibility == Visibility.Visible ? DragHandleHitArea.Height : 0;
        var requiredHeight = Math.Ceiling(
            handleHeight + ReaderText.LineHeight * Math.Max(1, _state.VisibleLines) +
            Surface.Padding.Top + Surface.Padding.Bottom +
            Surface.BorderThickness.Top + Surface.BorderThickness.Bottom + 2);
        Height = Math.Max(MinHeight, requiredHeight);
    }

    private void GoToLine(int lineIndex)
    {
        _state.CurrentLine = lineIndex;
        RenderLines();
        SaveState();
    }

    private void ToggleLock()
    {
        FlushPendingScroll();
        _wheelRemainder = 0;
        _state.IsLocked = !_state.IsLocked;
        Opacity = 1;
        SetReaderVisible(!_state.IsLocked || IsMouseOver);
        UpdateLockVisual();
        FitWindowToCharacters();
        SaveState();
    }

    private void ResetWindowPosition()
    {
        var workArea = SystemParameters.WorkArea;
        Left = workArea.Left + (workArea.Width - Width) / 2;
        Top = workArea.Bottom - Height - 96;
        SaveState();
    }

    private void ShowSettings()
    {
        if (_blankLinePreview is { IsVisible: true })
        {
            _blankLinePreview.Activate();
            return;
        }
        StopFastForward();
        if (_settingsWindow is { IsVisible: true })
        {
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(_state, ApplySettings);
        _settingsWindow.Owner = this;
        _trayMenu.ShowSettingsWindow(_settingsWindow);
    }

    private void ShowChapterList()
    {
        StopFastForward();
        if (_chapters.Count == 0)
        {
            return;
        }

        if (_chapterListWindow is { IsVisible: true })
        {
            _chapterListWindow.Activate();
            return;
        }

        _chapterListWindow = new ChapterListWindow(_chapters, _state.CurrentLine, GoToChapterLine);
        _chapterListWindow.Owner = this;
        _chapterListWindow.Show();
    }

    private void GoToChapterLine(int line)
    {
        if (line >= 0 && line < _lines.Count)
        {
            GoToLine(line);
        }
    }

    private string? ApplySettings(AppState updatedState)
    {
        var rewrap = _state.CharactersPerLine != updatedState.CharactersPerLine;
        _state.VisibleLines = updatedState.VisibleLines;
        _state.CharactersPerLine = updatedState.CharactersPerLine;
        _state.FontFamily = updatedState.FontFamily;
        _state.FontSize = updatedState.FontSize;
        _state.FontWeight = updatedState.FontWeight;
        _state.FontStyle = updatedState.FontStyle;
        _state.ForegroundColor = updatedState.ForegroundColor;
        _state.TextOpacity = updatedState.TextOpacity;
        _state.LineHeightMultiplier = updatedState.LineHeightMultiplier;
        if (rewrap && !string.IsNullOrWhiteSpace(_state.FilePath) && File.Exists(_state.FilePath))
        {
            LoadFile(_state.FilePath);
        }
        ApplyAppearance();
        RenderLines();
        SaveState();
        return null;
    }

    private void ShowHotkeySettings()
    {
        if (_hotkeySettingsWindow is { IsVisible: true })
        {
            _hotkeySettingsWindow.Activate();
            return;
        }

        StopFastForward();
        UnregisterHotkeys();
        _hotkeySettingsWindow = new HotkeySettingsWindow(_state, ApplyHotkeys);
        _hotkeySettingsWindow.Owner = this;
        _hotkeySettingsWindow.Closed += (_, _) =>
        {
            _hotkeySettingsWindow = null;
            if (!_isExiting)
            {
                UnregisterHotkeys();
                RegisterHotkeys();
            }
        };
        _trayMenu.ShowSettingsWindow(_hotkeySettingsWindow);
    }

    private string? ApplyHotkeys(AppState updatedState)
    {
        var error = Hotkeys.Validate(updatedState);
        if (error is not null) return error;
        StopFastForward();
        UnregisterHotkeys();
        foreach (var binding in Hotkeys.GetBindings(updatedState))
        {
            if (string.IsNullOrWhiteSpace(binding.Shortcut)) continue;
            if (!TryRegisterHotkey(binding))
            {
                UnregisterHotkeys();
                return $"{binding.Label}：{binding.Shortcut} 已被其他程序占用或被系统保留，请更换。";
            }
        }
        foreach (var binding in Hotkeys.GetBindings(updatedState))
        {
            Hotkeys.SetShortcut(_state, binding.Id, binding.Shortcut);
        }
        _state.FastForwardLinesPerSecond = updatedState.FastForwardLinesPerSecond;
        SaveState();
        return null;
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        _windowHandle = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(_windowHandle)?.AddHook(WindowMessageHook);
        RegisterHotkeys();
    }

    private void RegisterHotkeys()
    {
        var unavailable = new List<string>();
        foreach (var binding in Hotkeys.GetBindings(_state))
        {
            if (!string.IsNullOrWhiteSpace(binding.Shortcut) && !TryRegisterHotkey(binding))
                unavailable.Add($"{binding.Label}：{binding.Shortcut}");
        }
        if (unavailable.Count > 0)
        {
            Dispatcher.BeginInvoke(new Action(() => System.Windows.MessageBox.Show(
                "以下快捷键无效、重复或被占用，未能启用：\n" + string.Join("\n", unavailable) +
                "\n请从托盘菜单打开“快捷键设置”修改。", "快捷键提示", MessageBoxButton.OK, MessageBoxImage.Warning)));
        }
    }

    private bool TryRegisterHotkey(HotkeyBinding binding)
    {
        if (_registeredHotkeys.Contains(binding.Id)) return true;
        if (_windowHandle == IntPtr.Zero || !Hotkeys.TryParse(binding.Shortcut, out var modifiers, out var key) ||
            !RegisterHotKey(_windowHandle, binding.Id, modifiers | ModNoRepeat, key)) return false;
        _registeredHotkeys.Add(binding.Id);
        if (binding.Id == Hotkeys.FastForward)
        {
            _fastForwardModifiers = modifiers;
            _fastForwardKey = key;
        }
        return true;
    }

    private void UnregisterHotkeys()
    {
        foreach (var id in _registeredHotkeys) UnregisterHotKey(_windowHandle, id);
        _registeredHotkeys.Clear();
        _fastForwardModifiers = 0;
        _fastForwardKey = 0;
    }

    private IntPtr WindowMessageHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        var id = (int)wParam.ToInt64();
        if (message != WmHotkey || !_registeredHotkeys.Contains(id)) return IntPtr.Zero;
        handled = true;
        if (_hotkeySettingsWindow is { IsVisible: true }) return IntPtr.Zero;
        if (id != Hotkeys.FastForward) StopFastForward();
        switch (id)
        {
            case Hotkeys.Close: ExitApplication(); break;
            case Hotkeys.Hide:
                if (IsVisible) Hide();
                else Show();
                break;
            case Hotkeys.PreviousLine when CanNavigateWithHotkey(): MoveByLine(-1); break;
            case Hotkeys.NextLine when CanNavigateWithHotkey(): MoveByLine(1); break;
            case Hotkeys.PreviousChapter when CanNavigateWithHotkey(): GoToChapterOffset(-1); break;
            case Hotkeys.NextChapter when CanNavigateWithHotkey(): GoToChapterOffset(1); break;
            case Hotkeys.FastForward when CanNavigateWithHotkey(): StartFastForward(); break;
        }
        return IntPtr.Zero;
    }

    private bool CanNavigateWithHotkey() => IsVisible && _lines.Count > 0 &&
        _settingsWindow is not { IsVisible: true } && _chapterListWindow is not { IsVisible: true };

    private bool MoveByLine(int offset)
    {
        var maxLine = Math.Max(0, _lines.Count - Math.Max(1, _state.VisibleLines));
        var line = Math.Clamp(_state.CurrentLine + offset, 0, maxLine);
        if (line == _state.CurrentLine) return false;
        GoToLine(line);
        return true;
    }

    private void StartFastForward()
    {
        StopFastForward();
        if (!IsFastForwardKeyHeld() || !MoveByLine(1)) return;
        _lastFastForwardStep = TimeSpan.Zero;
        _fastForwardWatch.Restart();
        _fastForwardTimer.Start();
    }

    private void FastForwardTick(bool isKeyHeld)
    {
        if (!CanNavigateWithHotkey() || !isKeyHeld)
        {
            StopFastForward();
            return;
        }
        var elapsed = _fastForwardWatch.Elapsed;
        var interval = Hotkeys.FastForwardInterval(_state.FastForwardLinesPerSecond);
        if (elapsed - _lastFastForwardStep < interval) return;
        // Keep fixed time slots; skip missed slots rather than burst through overdue lines.
        _lastFastForwardStep = TimeSpan.FromTicks(elapsed.Ticks - elapsed.Ticks % interval.Ticks);
        if (!MoveByLine(1)) StopFastForward();
    }

    private bool IsFastForwardKeyHeld()
    {
        if (_fastForwardKey == 0 || !IsKeyDown((int)_fastForwardKey)) return false;
        uint heldModifiers = 0;
        if (IsKeyDown(0x12)) heldModifiers |= 1;
        if (IsKeyDown(0x11)) heldModifiers |= 2;
        if (IsKeyDown(0x10)) heldModifiers |= 4;
        if (IsKeyDown(0x5B) || IsKeyDown(0x5C)) heldModifiers |= 8;
        return heldModifiers == _fastForwardModifiers;
    }

    private static bool IsKeyDown(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;

    private void StopFastForward()
    {
        _fastForwardTimer.Stop();
        _fastForwardWatch.Reset();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    private void ApplyAppearance()
    {
        ReaderText.FontFamily = new System.Windows.Media.FontFamily(_state.FontFamily);
        ReaderText.FontSize = Math.Clamp(_state.FontSize, 8, 96);
        ReaderText.FontWeight = _state.FontWeight == "Bold" ? FontWeights.Bold : FontWeights.Normal;
        ReaderText.FontStyle = _state.FontStyle == "Italic" ? FontStyles.Italic : FontStyles.Normal;
        ReaderText.Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(_state.ForegroundColor));
        SetReaderVisible(!_state.IsLocked || IsMouseOver);
        ReaderText.LineHeight = ReaderText.FontSize * Math.Clamp(_state.LineHeightMultiplier, 1, 3);
        UpdateLockVisual();
        FitWindowToCharacters();
    }

    private void SetReaderVisible(bool visible)
    {
        ReaderText.Opacity = visible ? Math.Clamp(_state.TextOpacity, 0.1, 1) : 0;
    }

    private void UpdateLockVisual()
    {
        if (_state.IsLocked)
        {
            Surface.BorderBrush = System.Windows.Media.Brushes.Transparent;
            Surface.BorderThickness = new Thickness(0);
        }
        else
        {
            Surface.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(210, 230, 238, 248));
            Surface.BorderThickness = new Thickness(2);
        }

        DragHandleHitArea.Visibility = _state.IsLocked ? Visibility.Collapsed : Visibility.Visible;
    }

    private void DragHandle_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_state.IsLocked && e.LeftButton == MouseButtonState.Pressed)
        {
            e.Handled = true;
            try
            {
                DragMove();
            }
            catch (InvalidOperationException)
            {
                // The OS can cancel a drag if focus changes during the gesture.
            }
        }
    }

    private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!_state.IsLocked || !IsMouseOver || _lines.Count == 0)
        {
            return;
        }

        if (e.Delta != 0 && Math.Sign(_wheelRemainder) != Math.Sign(e.Delta)) _wheelRemainder = 0;
        _wheelRemainder += e.Delta;
        var lineDelta = _wheelRemainder / WheelDeltaPerLine;
        if (lineDelta != 0)
        {
            _wheelRemainder %= WheelDeltaPerLine;
            _pendingScrollLines -= lineDelta;
            if (!_scrollTimer.IsEnabled) FlushPendingScroll();
        }

        e.Handled = true;
    }

    private void FlushPendingScroll()
    {
        _scrollTimer.Stop();
        if (!_state.IsLocked || _pendingScrollLines == 0 || _lines.Count == 0)
        {
            _pendingScrollLines = 0;
            return;
        }

        var maxLine = Math.Max(0, _lines.Count - Math.Max(1, _state.VisibleLines));
        var nextLine = Math.Clamp(_state.CurrentLine + _pendingScrollLines, 0, maxLine);
        _pendingScrollLines = 0;
        if (nextLine == _state.CurrentLine)
        {
            return;
        }

        _state.CurrentLine = nextLine;
        RenderLines();
        SaveState();
        _scrollTimer.Start();
    }

    private void Window_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_state.IsLocked)
        {
            SetReaderVisible(true);
        }
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateLockVisual();
        Opacity = 1;
        SetReaderVisible(!_state.IsLocked || IsMouseOver);
    }

    private void Window_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _wheelRemainder = 0;
        FlushPendingScroll();
        if (_state.IsLocked)
        {
            SetReaderVisible(false);
        }
    }

    private void Window_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_state.IsLocked && ReaderText.Opacity == 0)
        {
            Window_MouseEnter(sender, e);
        }
    }

    private void Window_LocationChanged(object? sender, EventArgs e)
    {
        _state.WindowLeft = Left;
        _state.WindowTop = Top;
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        _state.WindowWidth = Width;
        _state.WindowHeight = Height;
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_isExiting)
        {
            return;
        }

        e.Cancel = true;
        StopFastForward();
        Hide();
    }

    private void ExitApplication()
    {
        if (TrySaveFinalState()) ShutdownApplication();
    }
    private async void SavePendingState(object? sender, EventArgs e)
    {
        _saveTimer.Stop();
        try { await _settingsWriter.SaveAsync(_state); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"Unable to save reader settings: {ex.Message}");
        }
    }

    private void SaveState()
    {
        if (_document is not null) _state.CurrentSourceOffset = _document.SourceOffset(_state.CurrentLine);
        _saveTimer.Stop();
        _saveTimer.Start();
    }
}
