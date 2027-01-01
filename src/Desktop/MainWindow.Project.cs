using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace McSimulator.Desktop;

public partial class MainWindow
{
    private const string ProjectFormat = "melsec-memory-project";
    private const int ProjectMaxBytes = 16 * 1024 * 1024;
    private bool projectBusy;
    private bool serverWritesAllowed;

    private sealed record MemoryProject(
        string Format, int Version, string Series, bool Demo, int MonitorFormat,
        Dictionary<string, ushort> Values, string[] Watch);

    private bool CanUseProject()
    {
        if (!ImportButton.IsEnabled)
        {
            SetNotice("CSV 읽기가 끝난 뒤 메모리 프로젝트를 사용하세요.");
            return false;
        }

        if (projectBusy || transitioning || server is not null || scenario is not null)
        {
            SetNotice("서버와 주기 시나리오를 중지한 뒤 메모리 프로젝트를 사용하세요.");
            return false;
        }

        return true;
    }

    private async void SaveMemoryProject(object sender, RoutedEventArgs e)
    {
        if (!CanUseProject())
        {
            return;
        }

        var dialog = new SaveFileDialog
        {
            FileName = "melsec-memory-project.json", Filter = "메모리 프로젝트 (*.json)|*.json", AddExtension = true
        };
        if (dialog.ShowDialog(this) != true || !CanUseProject())
        {
            return;
        }

        string series = (SeriesBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "q";
        bool demo = DemoBox.IsChecked == true;
        int format = MonitorFormatBox.SelectedIndex;
        var watch = rows.Select(row => row.Address).ToArray();
        try
        {
            SetProjectBusy(true);
            var count = await Task.Run(() =>
            {
                var values = memory.Export();
                foreach (var key in values.Keys.Concat(watch)) OperatorInput.Address(key, series=="iqr");
                var file = new MemoryProject(ProjectFormat, 1, series, demo, format, values, watch);
                EditorFile.Write(dialog.FileName, JsonSerializer.Serialize(file), report:true);
                return values.Count;
            });
            localMemoryChanged = false;
            SetNotice($"메모리 프로젝트를 저장했습니다. 저장값 {count:N0}개");
        }
        catch (Exception ex) when (ProjectError(ex))
        {
            ShowError($"프로젝트 저장 실패. {ex.Message}");
        }
        finally
        {
            SetProjectBusy(false);
        }
    }

    private async void OpenMemoryProject(object sender, RoutedEventArgs e)
    {
        if (!CanUseProject())
        {
            return;
        }

        var dialog = new OpenFileDialog { Filter = "메모리 프로젝트 (*.json)|*.json", CheckFileExists = true };
        if (dialog.ShowDialog(this) != true || !CanUseProject())
        {
            return;
        }

        if (localMemoryChanged && MessageBox.Show(this, "현재 메모리를 저장하지 않고 프로젝트를 열까요?",
                "메모리 프로젝트", MessageBoxButton.YesNo, MessageBoxImage.Question,
                MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            SetProjectBusy(true);
            var file = await Task.Run(() =>
            {
                var project = ReadMemoryProject(dialog.FileName);
                memory.Replace(project.Values);
                return project;
            });

            SeriesBox.SelectedIndex = file.Series switch { "iqr" => 1, "iqr-compat" => 2, _ => 0 };
            DemoBox.IsChecked = file.Demo;
            MonitorFormatBox.SelectedIndex = file.MonitorFormat;
            rows.Clear();
            watched.Clear();
            foreach (var address in file.Watch)
            {
                Watch(address, memory.Get(address));
            }

            RefreshMemoryRows();
            localMemoryChanged = false;
            SetNotice($"메모리 프로젝트를 열었습니다. 저장값 {file.Values.Count:N0}개, 모니터 주소 {file.Watch.Length:N0}개");
            EnqueueLog("조작", $"메모리 프로젝트 열기 {Path.GetFileName(dialog.FileName)}");
        }
        catch (Exception ex) when (ProjectError(ex))
        {
            ShowError($"프로젝트 열기 실패. {ex.Message}");
        }
        finally
        {
            SetProjectBusy(false);
        }
    }

    private static MemoryProject ReadMemoryProject(string path)
    {
        using var input = File.OpenRead(path);
        if (input.Length > ProjectMaxBytes)
        {
            throw new FormatException("메모리 프로젝트는 최대 16MB까지 열 수 있습니다.");
        }

        using var json = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = 6, AllowDuplicateProperties = false });
        var file = json.RootElement.Deserialize<MemoryProject>();
        if (file is not { Format: ProjectFormat, Version: 1, Watch.Length: <= WatchLimit, Values.Count: <= 262144 } ||
            file.Series is not ("q" or "iqr" or "iqr-compat") || file.MonitorFormat is < 0 or > 5 ||
            file.Watch.Any(string.IsNullOrWhiteSpace))
        {
            throw new FormatException("메모리 프로젝트 형식, 버전 또는 모니터 설정을 확인하세요.");
        }

        bool extended = file.Series=="iqr";
        foreach (var key in file.Values.Keys) OperatorInput.Address(key, extended);
        var addresses = file.Watch.Select(address => OperatorInput.Address(address, extended)).ToArray();
        if (addresses.Distinct(StringComparer.Ordinal).Count() != addresses.Length)
        {
            throw new FormatException("모니터 주소가 중복되었습니다.");
        }

        return file with { Watch = addresses };
    }

    private static bool ProjectError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or FormatException or JsonException or ArgumentException or InvalidOperationException;

    private void SetProjectBusy(bool busy)
    {
        projectBusy = busy;
        IsEnabled = !busy;
    }
}
