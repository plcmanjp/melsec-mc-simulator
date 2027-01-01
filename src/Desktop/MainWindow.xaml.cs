using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using McSimulator;
using Microsoft.Win32;

namespace McSimulator.Desktop;

public partial class MainWindow : Window
{
    private const int LogLimit = 600;
    private const int WatchLimit = 1024;
    private static readonly Brush RunningBrush = new SolidColorBrush(Color.FromRgb(0, 106, 96));
    private static readonly Brush StoppingBrush = new SolidColorBrush(Color.FromRgb(128, 78, 23));
    private static readonly Brush StoppedBrush = new SolidColorBrush(Color.FromRgb(54, 83, 93));

    private readonly DeviceMemory memory = new();
    private readonly ObservableCollection<MemoryRow> rows = [];
    private readonly Dictionary<string, MemoryRow> watched = new(StringComparer.Ordinal);
    private readonly ObservableCollection<string> logs = [];
    private readonly ConcurrentQueue<string> pendingLogs = new();
    private readonly DispatcherTimer refreshTimer;
    private VirtualPlc? server;
    private Fault appliedFault;
    private int delayMs = 500;
    private bool transitioning;
    private bool closing;
    private bool closedAfterStop;
    private bool localMemoryChanged;
    private bool ExtendedAddresses => (SeriesBox.SelectedItem as ComboBoxItem)?.Tag as string == "iqr";

    public MainWindow()
    {
        InitializeComponent();
        Width = Math.Clamp(SystemParameters.WorkArea.Width - 16, MinWidth, Width);
        Height = Math.Clamp(SystemParameters.WorkArea.Height - 16, MinHeight, Height);
        MemoryGrid.ItemsSource = rows;
        LogList.ItemsSource = logs;
        foreach (var address in new[] { "D100", "D101", "D102", "M0", "X0", "Y0" })
        {
            Watch(address, memory.Get(address));
        }

        refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        refreshTimer.Tick += Refresh;
        refreshTimer.Start();
        EnqueueLog("시스템", "가상 메모리를 준비했습니다.");
    }

    private void ScopeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (BindAddressBox is null || PeerAddressBox is null || UdpBox is null || TcpBox is null || WriteBox is null)
        {
            return;
        }

        WriteBox.IsChecked = false;
        var lan = ScopeBox.SelectedIndex == 1;
        BindAddressBox.IsEnabled = lan;
        PeerAddressBox.IsEnabled = lan;
        BindAddressBox.Text = lan ? "" : "127.0.0.1";
        PeerAddressBox.Clear();
        UpdateTransportAvailability();
    }

    private void TransportChanged(object sender, RoutedEventArgs e)
    {
        if (WriteBox is null)
        {
            return;
        }

        WriteBox.IsEnabled = (IsModbus || servo is null) && TcpBox.IsChecked == true;
        if (!WriteBox.IsEnabled)
        {
            WriteBox.IsChecked = false;
        }
    }

    private async void StartServer(object sender, RoutedEventArgs e)
    {
        if (server is not null || transitioning || projectBusy)
        {
            return;
        }

        VirtualPlc? candidate = null;
        try
        {
            var modbus = IsModbus;
            var station = modbus ? null : servo;
            var series = (SeriesBox.SelectedItem as ComboBoxItem)?.Tag as string;
            var options = OperatorInput.Connection(
                ScopeBox.SelectedIndex == 1, BindAddressBox.Text, PeerAddressBox.Text, PortBox.Text.Trim(),
                modbus || station is not null || TcpBox.IsChecked == true,
                !modbus && station is null && UdpBox.IsChecked == true,
                station is null && WriteBox.IsChecked == true,
                !modbus && (series is "iqr" or "iqr-compat"), memory) with { QCompatible = !modbus && series == "iqr-compat" };
            if (modbus)
            {
                options = options with { Modbus = modbusMemory, Unit = ReadModbusUnit(), Memory = null };
            }
            else if (station is not null)
            {
                options = options with
                {
                    Servo = station,
                    IqR = station.Preset == ServoPreset.RD77MS2,
                    Memory = null
                };
            }

            SetTransition("시작 중");
            candidate = new VirtualPlc(options) { Fault = modbus ? Fault.None : appliedFault, DelayMs = delayMs };
            candidate.Log += ReceiveServerLog;
            await Task.Run(candidate.Start);
            server = candidate;
            serverWritesAllowed = options.AllowWrites;
            FrameView.Attach(modbus);
            candidate = null;
            var transport = modbus ? $"Modbus TCP / Unit {options.Unit}" : options.Tcp && options.Udp ? "TCP / UDP" : options.Tcp ? "TCP" : "UDP";
            var access = options.AllowWrites ? "TCP 가상 메모리 쓰기 허용" : "클라이언트 읽기 전용";
            var peer = options.AllowedPeer is null ? "" : $"   허용 상대 {options.AllowedPeer}";
            var model = station is null ? (options.QCompatible ? "   iQ-R (Q 호환)" : "") : $"   {station.Preset}";
            ConnectionText.Text = $"{options.Address}:{options.Port}   {transport}   {access}{model}{peer}";
            SetNotice("서버를 시작했습니다.");
            EnqueueLog("조작", ConnectionText.Text);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException
                                      or SocketException or IOException or UnauthorizedAccessException)
        {
            if (candidate is not null)
            {
                candidate.Log -= ReceiveServerLog;
                try
                {
                    await Task.Run(async () => await candidate.DisposeAsync());
                }
                catch (Exception cleanupError) when (cleanupError is InvalidOperationException or IOException or SocketException)
                {
                    EnqueueLog("오류", $"시작 실패 후 정리 중 오류가 발생했습니다. {cleanupError.Message}");
                }
            }

            ShowError($"서버를 시작할 수 없습니다. {ex.Message}");
        }
        finally
        {
            SetIdleOrRunning();
        }
    }

    private async void StopServer(object sender, RoutedEventArgs e) => await StopCurrentServer();

    private async Task<bool> StopCurrentServer()
    {
        var running = server;
        if (running is null)
        {
            return true;
        }

        SetTransition("중지 중");
        try
        {
            await Task.Run(async () => await running.DisposeAsync());
            FrameView.Collect(running.Trace);
            if (running.IsModbus) modbusMemoryChanged |= running.HasAppliedWrites;
            else localMemoryChanged |= running.HasAppliedWrites;
            serverWritesAllowed = false;
            running.Log -= ReceiveServerLog;
            server = null;
            WriteBox.IsChecked = false;
            SetNotice("서버를 중지했습니다. 클라이언트 쓰기 허용을 해제했습니다.");
            EnqueueLog("조작", "서버 중지");
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or SocketException)
        {
            ShowError($"서버를 중지할 수 없습니다. {ex.Message}");
            return false;
        }
        finally
        {
            SetIdleOrRunning();
        }
    }

    private async void CloseWindow(object? sender, CancelEventArgs e)
    {
        if (closedAfterStop)
        {
            refreshTimer.Stop();
            return;
        }

        if (transitioning || closing || projectBusy || FrameView.FileBusy)
        {
            e.Cancel = true;
            return;
        }

        if ((localMemoryChanged || modbusMemoryChanged || (serverWritesAllowed && server != null)) &&
            MessageBox.Show(this, "창을 닫으면 메모리 값이 사라집니다. 종료할까요?", "가상 메모리",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }

        if (!Editor.ConfirmDiscard())
        {
            e.Cancel = true;
            return;
        }

        if (server is null && !Editor.Busy)
        {
            refreshTimer.Stop();
            return;
        }

        e.Cancel = true;
        closing = true;
        IsEnabled = false;
        // Yield even if disposal completes synchronously before asking WPF to close again.
        await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.Background);
        await Editor.CancelAndWait();
        var stopped = server is null || await StopCurrentServer();
        IsEnabled = true;
        closing = false;
        if (stopped)
        {
            closedAfterStop = true;
            Close();
        }
    }

    private void SetTransition(string state)
    {
        transitioning = true;
        ConnectionSettings.IsEnabled = false;
        StartButton.IsEnabled = false;
        StopButton.IsEnabled = false;
        ApplyFaultButton.IsEnabled = false;
        StateText.Text = state;
        StateBadge.Background = StoppingBrush;
    }

    private void SetIdleOrRunning()
    {
        transitioning = false;
        var running = server is not null;
        ConnectionSettings.IsEnabled = !running;
        StartButton.IsEnabled = !running;
        StopButton.IsEnabled = running;
        ApplyFaultButton.IsEnabled = true;
        StateText.Text = running ? "실행 중" : "중지";
        StateBadge.Background = running ? RunningBrush : StoppedBrush;
        if (!running)
        {
            ConnectionText.Text = "가상 PLC 서버가 중지되어 있습니다.";
        }
    }

    private void ReadDevice(object sender, RoutedEventArgs e)
    {
        try
        {
            var address = OperatorInput.Address(DeviceBox.Text, ExtendedAddresses);
            EnsureWatchCapacity([address]);
            var value = memory.Get(address);
            Watch(address, value);
            DeviceBox.Text = address;
            ValueBox.Text = value.ToString(CultureInfo.InvariantCulture);
            SetNotice($"{address}의 현재 값은 {value}입니다.");
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException or InvalidOperationException)
        {
            ShowError(ex.Message);
        }
    }

    private void WriteDevice(object sender, RoutedEventArgs e)
    {
        try
        {
            var address = OperatorInput.Address(DeviceBox.Text, ExtendedAddresses);
            var value = OperatorInput.Value(ValueBox.Text, address);
            EnsureWatchCapacity([address]);
            memory.Set(address, value);
            Watch(address, value);
            localMemoryChanged = true;
            DeviceBox.Text = address;
            ValueBox.Text = value.ToString(CultureInfo.InvariantCulture);
            SetNotice($"{address} 쓰기 성공. 값 {value}");
            EnqueueLog("조작", $"{address} = {value}");
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException or InvalidOperationException)
        {
            ShowError(ex.Message);
        }
    }

    private void SelectDevice(object sender, SelectionChangedEventArgs e)
    {
        if (MemoryGrid.SelectedItem is MemoryRow row)
        {
            DeviceBox.Text = row.Address;
            ValueBox.Text = row.Value.ToString(CultureInfo.InvariantCulture);
        }
    }

    private void UpdateDemo(object sender, RoutedEventArgs e)
    {
        memory.Demo = DemoBox.IsChecked == true;
        if (memory.Demo)
        {
            StopScenario();
        }

        EnqueueLog("조작", memory.Demo ? "호환 데모 자동값 켜짐" : "호환 데모 자동값 꺼짐");
    }

    private void FaultSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DelayBox is not null)
        {
            DelayBox.IsEnabled = FaultBox.SelectedIndex == 1;
        }
    }

    private void ApplyFault(object sender, RoutedEventArgs e)
    {
        var fault = (Fault)FaultBox.SelectedIndex;
        if (fault == Fault.Delay)
        {
            if (!int.TryParse(DelayBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var delay) ||
                delay is < 1 or > 10000)
            {
                ShowError("지연 시간은 1에서 10000ms 사이의 정수로 입력하세요.");
                return;
            }

            delayMs = delay;
        }

        appliedFault = fault;
        if (server is { } running)
        {
            running.DelayMs = delayMs;
            running.Fault = appliedFault;
        }

        var label = ((ComboBoxItem)FaultBox.SelectedItem).Content;
        var detail = fault == Fault.Delay ? $" ({delayMs}ms)" : "";
        FaultStateText.Text = $"설정된 응답 동작은 {label}{detail}입니다.";
        SetNotice(FaultStateText.Text);
        EnqueueLog("조작", $"응답 동작 설정 {label}{detail}");
    }

    private void EnsureWatchCapacity(IEnumerable<string> addresses)
    {
        if (watched.Count + addresses.Count(address => !watched.ContainsKey(address)) > WatchLimit)
        {
            throw new InvalidOperationException($"디바이스 목록은 최대 {WatchLimit}개까지 표시할 수 있습니다.");
        }
    }

    private void Watch(string address, ushort value)
    {
        if (watched.TryGetValue(address, out var current))
        {
            current.Value = value;
            return;
        }

        var row = new MemoryRow(address, value);
        watched.Add(address, row);
        rows.Add(row);
    }

    private void Refresh(object? sender, EventArgs e)
    {
        if (IsModbus)
        {
            RefreshModbus();
        }
        else if (servo is null)
        {
            if (!projectBusy)
            {
                RunScenario();
                RefreshMemoryRows();
            }
        }
        else
        {
            RefreshServoLamps();
        }

        var running = server;
        if (running is not null)
        {
            FrameView.Collect(running.Trace);
            CountersText.Text = $"연결 {running.Clients:N0}    요청 {running.Requests:N0}    오류 {running.Errors:N0}";
        }
        else
        {
            CountersText.Text = "연결 0    요청 0    오류 0";
        }

        FlushLogs();
    }

    private void ReceiveServerLog(string message) => EnqueueLog("통신", message);

    private void EnqueueLog(string category, string message)
    {
        pendingLogs.Enqueue($"[{DateTime.Now:HH:mm:ss.fff}] [{category}] {message}");
        while (pendingLogs.Count > LogLimit)
        {
            pendingLogs.TryDequeue(out _);
        }
    }

    private void FlushLogs()
    {
        var updated = false;
        for (var i = 0; i < LogLimit && pendingLogs.TryDequeue(out var item); i++)
        {
            logs.Add(item);
            updated = true;
        }

        while (logs.Count > LogLimit)
        {
            logs.RemoveAt(0);
        }

        if (updated && logs.Count > 0)
        {
            LogList.ScrollIntoView(logs[^1]);
        }
    }

    private async void ImportMemory(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "CSV 파일 (*.csv)|*.csv", CheckFileExists = true };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        ImportButton.IsEnabled = false;
        try
        {
            var values = await Task.Run(() =>
            {
                const int maximumBytes = 65536;
                using var stream = File.OpenRead(dialog.FileName);
                if (stream.Length > maximumBytes)
                {
                    throw new FormatException("CSV 파일은 최대 64KB까지 불러올 수 있습니다.");
                }

                using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
                var lines = new List<string>();
                while (reader.ReadLine() is { } line)
                {
                    lines.Add(line);
                }

                return OperatorInput.ParseCsv([.. lines]);
            });

            if (IsModbus || servo is not null)
            {
                SetNotice("CSV는 일반 MC 프로필에서 불러올 수 있습니다.");
                return;
            }

            EnsureWatchCapacity(values.Keys);
            foreach (var address in values.Keys) OperatorInput.Address(address,ExtendedAddresses);
            memory.SetMany(values);
            foreach (var (address, value) in values)
            {
                Watch(address, value);
            }

            localMemoryChanged |= values.Count != 0;
            SetNotice($"CSV에서 {values.Count}개 값을 불러왔습니다.");
            EnqueueLog("조작", $"CSV 메모리 가져오기 {values.Count}개");
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException
                                      or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowError($"CSV를 불러올 수 없습니다. {ex.Message}");
        }
        finally
        {
            ImportButton.IsEnabled = true;
        }
    }

    private async void ExportMemory(object sender, RoutedEventArgs e)
    {
        var lines = new List<string>(rows.Count + 1) { "Address,Value" };
        lines.AddRange(rows.Select(row => $"{row.Address},{memory.Get(row.Address).ToString(CultureInfo.InvariantCulture)}"));
        await SaveLines("CSV 파일 (*.csv)|*.csv", "melsec-memory.csv", lines);
    }

    private async void ExportLog(object sender, RoutedEventArgs e)
    {
        FlushLogs();
        await SaveLines("텍스트 파일 (*.txt)|*.txt", "melsec-events.txt", logs.ToArray());
    }

    private async Task SaveLines(string filter, string fileName, IReadOnlyCollection<string> lines)
    {
        var dialog = new SaveFileDialog { Filter = filter, FileName = fileName, AddExtension = true };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            await Task.Run(() => File.WriteAllLines(dialog.FileName, lines, new UTF8Encoding(true)));
            SetNotice($"파일을 저장했습니다. {Path.GetFileName(dialog.FileName)}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowError($"파일을 저장할 수 없습니다. {ex.Message}");
        }
    }

    private void SetNotice(string message) => Notice.Text = message;

    private void ShowError(string message)
    {
        SetNotice(message);
        EnqueueLog("오류", message);
    }

    private sealed class MemoryRow(string address, ushort value) : INotifyPropertyChanged
    {
        private ushort value = value;
        private string decoded = "";

        public string Address { get; } = address;

        public ushort Value
        {
            get => value;
            set
            {
                if (this.value != value)
                {
                    this.value = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value)));
                }
            }
        }

        public string Decoded
        {
            get => decoded;
            set
            {
                if (decoded != value)
                {
                    decoded = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Decoded)));
                }
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
