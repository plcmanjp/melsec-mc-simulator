using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using McSimulator;
using Microsoft.Win32;

namespace McSimulator.Desktop;

public partial class FrameInspector : UserControl
{
    private const int Limit = 1024;
    private const long MaxCaptureBytes = 24 * 1024 * 1024;
    private const string CaptureKind = "melsec-frame-capture";
    private sealed record Capture(string Format, int Version, bool Modbus, CapturedFrame[] Entries);

    private readonly ObservableCollection<FrameRow> live = [];
    private readonly DispatcherTimer playback = new();
    private Capture? offline;
    private long lastSequence;
    private long? originTick;
    private bool liveModbus;
    private bool showingOffline;
    private bool fileBusy;
    internal bool FileBusy => fileBusy;
    private long missed;
    private int nextPlaybackIndex;
    private long noticeUntil;

    public FrameInspector()
    {
        InitializeComponent();
        Frames.ItemsSource = live;
        playback.Tick += PlaybackTick;
        Unloaded += (_, _) => StopPlayback();
    }

    internal void Attach(bool modbus)
    {
        liveModbus = modbus;
        lastSequence = 0;
        originTick = null;
        missed = 0;
        live.Clear();
        if (!showingOffline)
        {
            LiveStatus();
        }
    }

    internal void Collect(ReadTrace trace)
    {
        var entries = trace.Snapshot(lastSequence);
        foreach (var entry in entries)
        {
            missed += Math.Max(0, entry.sequence - lastSequence - 1);
            lastSequence = entry.sequence;
            originTick ??= entry.ticks;
            var ms = (entry.ticks - originTick.Value) * (1000.0 / Stopwatch.Frequency);
            var raw = new CapturedFrame(entry.sequence, ms, entry.connection, entry.request, entry.response, entry.mode, entry.reason);
            if (live.Count == Limit)
            {
                live.RemoveAt(0);
            }

            live.Add(raw.Describe(liveModbus));
        }

        if (!showingOffline && entries.Length != 0)
        {
            if (FollowLive.IsChecked == true)
            {
                Frames.SelectedIndex = live.Count - 1;
                Frames.ScrollIntoView(live[^1]);
            }

            LiveStatus();
        }
    }

    private void LiveStatus()
    {
        if (fileBusy || Environment.TickCount64 < noticeUntil)
        {
            return;
        }

        var missing = missed == 0 ? "" : $"   기록 간격 중 누락 {missed:N0}건";
        Status.Text = $"실시간 보기   최근 {live.Count:N0}건 / 최대 {Limit:N0}건{missing}";
    }

    private void ShowLive(object sender, RoutedEventArgs e)
    {
        StopPlayback();
        showingOffline = false;
        Frames.ItemsSource = live;
        FollowLive.IsEnabled = true;
        noticeUntil = 0;
        PlayButton.IsEnabled = StepButton.IsEnabled = false;
        LiveStatus();
    }

    private static string DisplayHex(string hex) =>
        BitConverter.ToString(Convert.FromHexString(hex)).Replace('-', ' ');

    private void SelectFrame(object sender, SelectionChangedEventArgs e)
    {
        if (Frames.SelectedItem is not FrameRow row)
        {
            RequestHex.Clear();
            ResponseHex.Clear();
            return;
        }

        RequestHex.Text = DisplayHex(row.Frame.Request);
        ResponseHex.Text = row.Frame.Response is string response ? DisplayHex(response) : "응답 없음";
        RequestHex.ToolTip = $"연결 {row.Frame.Connection} / 동작 {row.Frame.Mode} / 결과 {row.Frame.Reason}";
        ResponseHex.ToolTip = RequestHex.ToolTip;
    }

    private async void SaveCapture(object sender, RoutedEventArgs e)
    {
        if (fileBusy)
        {
            return;
        }

        var capture = showingOffline ? offline! :
            new Capture(CaptureKind, 1, liveModbus, live.Select(frame => frame.Frame).ToArray());
        if (capture.Entries.Length == 0)
        {
            FileNotice("저장할 프레임이 없습니다.");
            return;
        }

        var dialog = new SaveFileDialog
        {
            Filter = "통신 기록 (*.json)|*.json", FileName = "melsec-frames.json", AddExtension = true
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
        {
            return;
        }

        try
        {
            SetFileBusy(true);
            await Task.Run(() => EditorFile.Write(dialog.FileName, JsonSerializer.Serialize(capture), report:true));
            FileNotice($"통신 기록 {capture.Entries.Length:N0}건을 저장했습니다.");
        }
        catch (Exception ex) when (FileError(ex))
        {
            FileNotice($"기록 저장 실패. {ex.Message}");
        }
        finally
        {
            SetFileBusy(false);
        }
    }

    private async void OpenCapture(object sender, RoutedEventArgs e)
    {
        if (fileBusy)
        {
            return;
        }

        var dialog = new OpenFileDialog { Filter = "통신 기록 (*.json)|*.json", CheckFileExists = true };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
        {
            return;
        }

        StopPlayback();
        try
        {
            SetFileBusy(true);
            var parsed = await Task.Run(() =>
            {
                var capture = ReadCapture(dialog.FileName);
                return (Capture: capture, Rows: capture.Entries.Select(frame => frame.Describe(capture.Modbus)).ToArray());
            });
            offline = parsed.Capture;
            showingOffline = true;
            nextPlaybackIndex = 0;
            Frames.ItemsSource = parsed.Rows;
            Frames.SelectedIndex = -1;
            OfflineStatus("열기 완료");
        }
        catch (Exception ex) when (FileError(ex))
        {
            FileNotice($"기록 열기 실패. {ex.Message}");
        }
        finally
        {
            SetFileBusy(false);
        }
    }

    private void FileNotice(string message)
    {
        Status.Text = message;
        noticeUntil = Environment.TickCount64 + 4000;
    }

    private static bool FileError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or FormatException or JsonException or ArgumentException;

    private void SetFileBusy(bool busy)
    {
        fileBusy = busy;
        Toolbar.IsEnabled = !busy;
        FollowLive.IsEnabled = !showingOffline;
        PlayButton.IsEnabled = StepButton.IsEnabled = showingOffline;
    }

    private static Capture ReadCapture(string path)
    {
        using var input = File.OpenRead(path);
        if (input.Length > MaxCaptureBytes)
        {
            throw new FormatException("통신 기록은 최대 24MB까지 열 수 있습니다.");
        }

        using var json = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = 6, AllowDuplicateProperties = false });
        var capture = json.RootElement.Deserialize<Capture>();
        if (capture is not { Format: CaptureKind, Version: 1, Entries.Length: > 0 and <= Limit })
        {
            throw new FormatException("지원하는 통신 기록 형식과 버전을 확인하세요.");
        }

        long last = 0;
        double elapsed = 0;
        foreach (var entry in capture.Entries)
        {
            if (entry is null || entry.Sequence <= last || entry.Connection < 0 ||
                !double.IsFinite(entry.ElapsedMs) || entry.ElapsedMs < elapsed ||
                !IsHex(entry.Request) || (entry.Response is not null && !IsHex(entry.Response)) ||
                entry.Mode is not { Length: <= 100 } || entry.Reason is not { Length: <= 200 })
            {
                throw new FormatException("프레임 순서, 시간 또는 HEX를 확인하세요.");
            }

            last = entry.Sequence;
            elapsed = entry.ElapsedMs;
        }

        return capture;
    }

    private static bool IsHex(string? text) =>
        text is { Length: > 0 and <= 8192 } && text.Length % 2 == 0 && text.All(Uri.IsHexDigit);

    private void PlayCapture(object sender, RoutedEventArgs e)
    {
        if (playback.IsEnabled)
        {
            StopPlayback();
            OfflineStatus("일시 정지");
            return;
        }

        if (offline is null)
        {
            return;
        }

        if (nextPlaybackIndex >= offline.Entries.Length)
        {
            nextPlaybackIndex = 0;
        }

        PlayButton.Content = "일시 정지";
        StepButton.IsEnabled = false;
        AdvancePlayback(timed:true);
    }

    private void StepCapture(object sender, RoutedEventArgs e)
    {
        if (offline is null)
        {
            return;
        }

        if (nextPlaybackIndex >= offline.Entries.Length)
        {
            nextPlaybackIndex = 0;
        }

        AdvancePlayback(timed:false);
    }

    private void PlaybackTick(object? sender, EventArgs e) => AdvancePlayback(timed:true);

    private void AdvancePlayback(bool timed)
    {
        if (offline is not { } capture || !showingOffline)
        {
            StopPlayback();
            return;
        }

        int index = nextPlaybackIndex++;
        Frames.SelectedIndex = index;
        Frames.ScrollIntoView(Frames.Items[index]);
        if (nextPlaybackIndex == capture.Entries.Length)
        {
            StopPlayback();
            OfflineStatus("끝");
            return;
        }

        OfflineStatus(timed ? "재생 중" : "한 프레임 이동");
        if (timed)
        {
            var delay = capture.Entries[nextPlaybackIndex].ElapsedMs - capture.Entries[index].ElapsedMs;
            playback.Interval = TimeSpan.FromMilliseconds(Math.Clamp(delay, 25, 86_400_000));
            playback.Start();
        }
    }

    private void StopPlayback()
    {
        playback.Stop();
        PlayButton.Content = "재생";
        StepButton.IsEnabled = showingOffline;
    }

    private void OfflineStatus(string state) =>
        Status.Text = $"오프라인 재생   {nextPlaybackIndex:N0} / {offline!.Entries.Length:N0}건   {state}   화면 표시 전용";
}
