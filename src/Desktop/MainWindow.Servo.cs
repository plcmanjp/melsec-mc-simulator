using System.Windows;
using System.Windows.Controls;
using McSimulator;

namespace McSimulator.Desktop;

public partial class MainWindow
{
    private ServoStation? servo;

    private void SeriesChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ServoTab is null)
        {
            return;
        }

        var preset = SeriesBox.SelectedItem switch
        {
            ComboBoxItem { Tag: "QD77MS4" } => ServoPreset.QD77MS4,
            ComboBoxItem { Tag: "RD77MS2" } => ServoPreset.RD77MS2,
            _ => (ServoPreset?)null
        };

        if (scenario != null && !ExtendedAddresses && Device.Parse(scenario.Address).Index>0xffffff)
        {
            StopScenario();
            SetNotice("주소 범위가 변경되어 주기 시나리오를 중지했습니다.");
        }
        if (preset is { } model)
        {
            StopScenario();
            WriteBox.IsChecked = false;
            var station = new ServoStation(model) { Mode = LampMode.Toggle };
            servo = station;
            ConfigureServoTab(station);
            ServoTab.Visibility = Visibility.Visible;
            WorkspaceTabs.SelectedItem = ServoTab;
            MemoryTab.Visibility = Visibility.Collapsed;
            ScenarioTab.Visibility = Visibility.Collapsed;
            SetNotice($"{model}을 선택했습니다. 서버를 시작하면 TCP 읽기에 응답합니다.");
            EnqueueLog("조작", $"{model} 서보 프리셋 선택");
        }
        else if (servo is not null)
        {
            servo = null;
            MemoryTab.Visibility = Visibility.Visible;
            ScenarioTab.Visibility = Visibility.Visible;
            WorkspaceTabs.SelectedItem = MemoryTab;
            ServoTab.Visibility = Visibility.Collapsed;
            SetNotice("일반 PLC 프로필을 선택했습니다.");
            EnqueueLog("조작", "일반 PLC 프로필 선택");
        }

        UpdateTransportAvailability();
    }

    private void UpdateTransportAvailability()
    {
        var tcpOnly = ScopeBox.SelectedIndex == 1 || servo is not null;
        if (tcpOnly)
        {
            TcpBox.IsChecked = true;
            UdpBox.IsChecked = false;
        }

        TcpBox.IsEnabled = !tcpOnly;
        UdpBox.IsEnabled = !tcpOnly;
        WriteBox.IsEnabled = servo is null && TcpBox.IsChecked == true;
    }

    private void ConfigureServoTab(ServoStation station)
    {
        var model = station.Preset;
        ServoModuleText.Text = $"{model} 서보 모듈";
        var read = model == ServoPreset.QD77MS4 ? "0401/0080" : "0401/0082";
        ServoRequestText.Text = $@"선두 U1 (시작 I/O 0010), 1축 시작 주소 U1\G{station.BaseAddress}    버퍼 읽기 {read}    X 입력 읽기 0401/0001";
        ServoSignalText.Text = model == ServoPreset.QD77MS4
            ? "BUSY X1C    축 에러 X18"
            : @"BUSY X20    축 에러 U1\G2417.D";
        var data = station.ReadBuffer(station.BaseAddress, 100);
        int Pair(int index) => data[index] | (data[index + 1] << 16);
        ServoValues.Text = $"현재 위치  {Pair(0)}       목표 위치  {Pair(18)}\n" +
            $"현재 속도  {Pair(12)}       지령 속도  {Pair(10)}\n" +
            $"모터 전류  {unchecked((short)data[56]) / 10.0:F1}%       토크  {data[79]}%       피크 토크  {data[80]}%\n" +
            $"축 알람  {data[6]}       경고  {data[7]}       서보 알람  {data[88]}";
        ServoLampModeBox.SelectedIndex = 0;
        RefreshServoLamps();
    }

    private void ServoLampModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (servo is not { } station)
        {
            return;
        }

        var mode = ServoLampModeBox.SelectedIndex switch
        {
            1 => LampMode.On,
            2 => LampMode.Off,
            _ => LampMode.Toggle
        };
        if (station.Mode == mode)
        {
            return;
        }

        station.Mode = mode;
        RefreshServoLamps();
        var label = (ServoLampModeBox.SelectedItem as ComboBoxItem)?.Content;
        EnqueueLog("조작", $"{station.Preset} 램프 모드 변경. {label}");
    }

    private void RefreshServoLamps()
    {
        if (servo is not { } station)
        {
            return;
        }

        var on = station.LampsOn;
        ServoLampStateText.Text = on ? "켜짐" : "꺼짐";
        ServoLampBadge.Background = on ? RunningBrush : StoppedBrush;
    }
}
