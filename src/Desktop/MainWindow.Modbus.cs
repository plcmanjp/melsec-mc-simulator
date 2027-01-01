using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using McSimulator;

namespace McSimulator.Desktop;

public partial class MainWindow
{
    private const string McConnectionHint = "사설 LAN은 지정한 상대 IP의 TCP 접속만 받습니다. 접속 범위를 변경하거나 서버를 중지하면 쓰기 허용이 해제됩니다.";
    private readonly ModbusMemory modbusMemory = new();
    private bool modbusMemoryChanged;
    private bool IsModbus => ProtocolBox?.SelectedIndex == 1;

    private void ProtocolChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ModbusTab is null)
        {
            return;
        }

        var modbus = IsModbus;
        if (modbus)
        {
            StopScenario();
        }

        ScopeBox.SelectedIndex = 0;
        WriteBox.IsChecked = false;
        SeriesLabel.Visibility = SeriesBox.Visibility = Show(!modbus);
        ModbusUnitLabel.Visibility = ModbusUnitBox.Visibility = Show(modbus);
        ConnectionHint.Text = modbus
            ? "기본은 이 PC에서 읽기 전용입니다. 사설 LAN은 인증이 없으므로 격리된 시험망에서만 사용하세요."
            : McConnectionHint;
        RefreshProfileTabs();
        UpdateTransportAvailability();
        SetNotice(modbus ? "Modbus TCP를 선택했습니다." : "MELSEC MC를 선택했습니다.");
    }

    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private void RefreshProfileTabs()
    {
        var modbus = IsModbus;
        var ordinaryMc = !modbus && servo is null;
        var next = modbus ? ModbusTab : ordinaryMc ? MemoryTab : ServoTab;
        next.Visibility = Visibility.Visible;
        WorkspaceTabs.SelectedItem = next;
        ModbusTab.Visibility = ModbusFaultTab.Visibility = Show(modbus);
        MemoryTab.Visibility = ScenarioTab.Visibility = Show(ordinaryMc);
        ServoTab.Visibility = Show(!modbus && servo is not null);
        FaultTab.Visibility = Show(!modbus);
    }

    private byte ReadModbusUnit()
    {
        return (byte)ModbusNumber(ModbusUnitBox.Text, 1, 247, "Unit ID");
    }

    private static int ModbusNumber(string text, int minimum, int maximum, string label)
    {
        if (int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) &&
            value >= minimum && value <= maximum)
        {
            return value;
        }

        throw new FormatException($"{label}에 {minimum}~{maximum} 사이의 십진 정수를 입력하세요.");
    }

    private void ModbusRangeChanged(object sender, RoutedEventArgs e)
    {
        if (ModbusGrid is not null)
        {
            ModbusGrid.ItemsSource = null;
        }
    }

    private void ReadModbus(object sender, RoutedEventArgs e)
    {
        try
        {
            var region = (string)((ComboBoxItem)ModbusRegionBox.SelectedItem).Tag;
            var first = ModbusNumber(ModbusStartBox.Text, 0, 65535, "시작 주소");
            var key = $"{region}:{first}";
            var maximum = ModbusMemory.IsBit(key) ? 2000 : 125;
            var count = ModbusNumber(ModbusCountBox.Text, 1, maximum, "점수");
            if (first + count > 65536)
            {
                throw new FormatException("마지막 주소가 65535를 초과합니다.");
            }

            displayedPhase = modbusMemory.Phase;
            var values = modbusMemory.Read(key, count);
            ModbusGrid.ItemsSource = values.Select((value, index) => new MemoryRow($"{region}:{first + index}", value)).ToArray();
            ModbusGrid.SelectedIndex = 0;
            SetNotice($"{key}부터 {count}점을 조회했습니다.");
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            ShowError(ex.Message);
        }
    }

    private long displayedPhase;
    private ushort editBaseline;

    private void ShowModbusValue(ushort value)
    {
        editBaseline = value;
        ModbusValueBox.Text = value.ToString(CultureInfo.InvariantCulture);
    }

    private void RefreshModbus()
    {
        if (ModbusGrid.ItemsSource is not MemoryRow[] rows || rows.Length == 0)
            return;
        var phase = modbusMemory.Phase;
        if (phase == displayedPhase)
            return;

        // Update the source array in address order, independent of view sorting and pending edits.
        var values = modbusMemory.Read(rows[0].Address, rows.Length);
        for (var i = 0; i < rows.Length; i++)
            rows[i].Value = values[i];
        if (ModbusGrid.SelectedItem is MemoryRow selected && selected.Value != editBaseline &&
            ModbusValueBox.Text == editBaseline.ToString(CultureInfo.InvariantCulture))
            ShowModbusValue(selected.Value);
        displayedPhase = phase;
    }

    private void SelectModbusRow(object sender, SelectionChangedEventArgs e)
    {
        var row = ModbusGrid.SelectedItem as MemoryRow;
        ModbusEditAddress.Text = row?.Address ?? "";
        if (row is null) ModbusValueBox.Clear();
        else ShowModbusValue(row.Value);
        ModbusWriteButton.IsEnabled = row is not null;
    }

    private void WriteModbus(object sender, RoutedEventArgs e)
    {
        if (ModbusGrid.SelectedItem is not MemoryRow row)
        {
            return;
        }

        try
        {
            var maximum = ModbusMemory.IsBit(row.Address) ? 1 : 65535;
            var value = (ushort)ModbusNumber(ModbusValueBox.Text, 0, maximum, "값");
            if (!modbusMemory.TryEdit(row.Address, editBaseline, value))
            {
                SetNotice("편집 중에 값이 바뀌어 적용하지 않았습니다. 다시 조회하고 입력하세요.");
                return;
            }
            ShowModbusValue(value);
            row.Value = value;
            modbusMemoryChanged = true;
            SetNotice($"{row.Address} 로컬 값 적용 완료. 값 {value}");
            EnqueueLog("조작", $"Modbus {row.Address} = {value}");
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException)
        {
            ShowError(ex.Message);
        }
    }

    private void EnableModbusFailure(object sender, RoutedEventArgs e)
    {
        try
        {
            var coil = ModbusNumber(ModbusFailCoilBox.Text, 0, 65535, "Coil 주소");
            modbusMemory.FailCoil = coil;
            ModbusFailureText.Text = $"FC01 요청 범위에 coil:{coil}이 포함되면 예외 04를 반환합니다.";
            SetNotice(ModbusFailureText.Text);
            EnqueueLog("조작", $"Modbus FC01 예외 04 설정. coil:{coil}");
        }
        catch (FormatException ex)
        {
            ShowError(ex.Message);
        }
    }

    private void ClearModbusFailure(object sender, RoutedEventArgs e)
    {
        modbusMemory.FailCoil = null;
        ModbusFailureText.Text = "FC01 정상 응답";
        SetNotice("FC01 실패 설정을 해제했습니다.");
        EnqueueLog("조작", "Modbus FC01 예외 04 해제");
    }
}
