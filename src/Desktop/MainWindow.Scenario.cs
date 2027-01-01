using System.Globalization;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;
using System.Windows.Controls;
using System.Windows;
using System.Windows.Media;

namespace McSimulator.Desktop;

public partial class MainWindow
{
    private readonly Queue<(long Time, ushort Value)> scenarioHistory = new();
    private PeriodicScenario? scenario;
    private long scenarioOrigin;

    private sealed record Recipe(string Address, int Interval, int Mode);

    private Recipe ValidateRecipe(Recipe? input)
    {
        if (input is null || string.IsNullOrWhiteSpace(input.Address) || input.Mode is < 0 or > 5)
            throw new FormatException("주소와 시나리오 종류를 확인하세요.");
        var address = OperatorInput.Address(input.Address, ExtendedAddresses);
        bool bit = input.Mode is 1 or 4;
        if (OperatorInput.IsBit(address) != bit)
            throw new FormatException(bit ? "비트 주소를 입력하세요." : "워드 주소를 입력하세요.");
        if (input.Interval is < 250 or > 60000 || input.Interval % 250 != 0)
            throw new FormatException("주기는 250에서 60000ms 사이에서 250ms 단위로 입력하세요.");
        return input with { Address = address };
    }

    private Recipe Settings()
    {
        int.TryParse(IntervalBox.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int ms);
        return ValidateRecipe(new(ScenarioAddressBox.Text, ms, ScenarioModeBox.SelectedIndex));
    }

    private async void SaveScenario(object sender, RoutedEventArgs e)
    {
        try { await SaveLines("JSON (*.json)|*.json", "scenario.json", [JsonSerializer.Serialize(Settings())]); }
        catch (FormatException ex) { ShowError(ex.Message); }
    }

    private async void LoadScenario(object sender, RoutedEventArgs e)
    {
        if (scenario is not null)
        {
            SetNotice("시나리오를 중지한 뒤 설정을 여세요.");
            return;
        }

        var dialog = new OpenFileDialog { Filter = "JSON (*.json)|*.json" };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        LoadScenarioButton.IsEnabled = false;
        try
        {
            var loaded = await Task.Run(() =>
            {
                using var file = File.OpenRead(dialog.FileName);
                if (file.Length > 4096)
                {
                    throw new FormatException("설정 파일은 최대 4KB입니다.");
                }

                return JsonSerializer.Deserialize<Recipe>(file);
            });
            if (scenario is not null || IsModbus || servo is not null || projectBusy)
            {
                SetNotice("시나리오 설정은 중지된 일반 MC 시나리오에서 열 수 있습니다.");
                return;
            }

            var recipe = ValidateRecipe(loaded);
            ScenarioAddressBox.Text = recipe.Address;
            ScenarioModeBox.SelectedIndex = recipe.Mode;
            IntervalBox.Text = recipe.Interval.ToString(CultureInfo.InvariantCulture);
            SetNotice("시나리오 설정을 불러왔습니다. 시작 전에 주소를 확인하세요.");
        }
        catch (Exception ex) when (ex is FormatException or JsonException or IOException or UnauthorizedAccessException)
        {
            ShowError(ex.Message);
        }
        finally
        {
            LoadScenarioButton.IsEnabled = true;
        }
    }

    private void StartScenario(object sender, RoutedEventArgs e)
    {
        if (scenario is not null)
        {
            return;
        }

        try
        {
            var (address, interval, mode) = Settings();

            EnsureWatchCapacity([address]);
            DemoBox.IsChecked = false;
            Watch(address, memory.Get(address));
            if (mode == 4) { memory.Set(address,1); localMemoryChanged = true; }
            scenario = new PeriodicScenario(address, interval, mode);
            scenarioOrigin = Environment.TickCount64;
            scenarioHistory.Clear();
            RecordScenarioValue(memory.Get(address), scenarioOrigin);
            ScenarioState.Text = $"{address} / {((ComboBoxItem)ScenarioModeBox.SelectedItem).Content} / {interval} ms";
            ScenarioSettings.IsEnabled = false;
            StartScenarioButton.IsEnabled = false;
            StopScenarioButton.IsEnabled = true;
            SetNotice(ScenarioState.Text);
            EnqueueLog("조작", $"주기 시나리오 시작. {ScenarioState.Text}");
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException or InvalidOperationException)
        {
            ShowError(ex.Message);
        }
    }

    private void StopScenarioClick(object sender, RoutedEventArgs e) => StopScenario();

    private void StopScenario()
    {
        if (scenario is null)
        {
            return;
        }

        if (scenario.Mode == 4)
        {
            memory.Set(scenario.Address, 0);
            RecordScenarioValue(0, Environment.TickCount64);
        }
        scenario = null;
        ScenarioState.Text = "시나리오가 중지되어 있습니다.";
        ScenarioSettings.IsEnabled = true;
        StartScenarioButton.IsEnabled = true;
        StopScenarioButton.IsEnabled = false;
        EnqueueLog("조작", "주기 시나리오 중지");
    }

    private void RunScenario()
    {
        var now = Environment.TickCount64;
        if (scenario is not { } active || now < active.NextTick)
        {
            return;
        }

        var previous = memory.Get(active.Address);
        if (active.Mode == 4) { StopScenario(); return; }
        ushort next = active.Mode switch
        {
            1 => (ushort)(previous == 0 ? 1 : 0),
            2 => (ushort)Random.Shared.Next(100,201),
            3 => (ushort)Math.Round(2000 + 2000 * Math.Sin(++active.Phase * Math.PI / 10)),
            5 => (ushort)(previous == 0 ? 10 : previous == 10 ? 20 : 0),
            _ => unchecked((ushort)(previous + 1))
        };
        try
        {
            memory.Set(active.Address, next);
            RecordScenarioValue(next, now);
            localMemoryChanged = true;
            active.NextTick = now + active.Interval;
        }
        catch (InvalidOperationException ex)
        {
            StopScenario();
            ShowError($"주기 시나리오를 중지했습니다. {ex.Message}");
        }
    }

    private void RecordScenarioValue(ushort value, long timestamp)
    {
        scenarioHistory.Enqueue((timestamp - scenarioOrigin, value));
        if (scenarioHistory.Count > 60)
        {
            scenarioHistory.Dequeue();
        }

        var first = scenarioHistory.Peek().Time;
        var last = timestamp - scenarioOrigin;
        var low = scenarioHistory.Min(sample => sample.Value);
        var high = scenarioHistory.Max(sample => sample.Value);
        double duration = Math.Max(1, last - first);
        double span = Math.Max(1, high - low);
        var points = new PointCollection(scenarioHistory.Select(sample =>
            new Point(2 + 316 * (sample.Time - first) / duration, 60 - 56 * (sample.Value - low) / span)));
        if (points.Count == 1)
        {
            points.Add(new Point(318, points[0].Y));
        }

        ScenarioPlot.Points = points;
        ScenarioSampleText.Text = $"경과 {last / 1000.0:F2}초   현재 {value:N0}   최근 {scenarioHistory.Count}점 범위 {low:N0}~{high:N0}";
    }

    private sealed class PeriodicScenario(string address, int interval, int mode)
    {
        public string Address { get; } = address;
        public int Interval { get; } = interval;
        public int Mode { get; } = mode;
        public long Phase { get; set; }
        public long NextTick { get; set; } = Environment.TickCount64 + interval;
    }
}
