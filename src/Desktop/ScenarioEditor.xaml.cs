using System.IO;
using System.Net.Sockets;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using McSimulator.Scenarios;
using Microsoft.Win32;

namespace McSimulator.Desktop;

public partial class ScenarioEditor : UserControl
{
    private readonly record struct Row(int Step, string Address, string Expected, string Actual,
        string Verdict, string Time, string Detail);
    private string saved = "";
    private string source = "";
    private string? inputPath;
    private bool replacing;
    private Report? report;
    private CancellationTokenSource? cancellation;
    private Task pending = Task.CompletedTask;
    internal bool Busy => cancellation != null;

    public ScenarioEditor()
    {
        InitializeComponent();
        SizeChanged += (_, _) => LayoutRoot.Height = Math.Max(386, ActualHeight - 1);
        PresetBox.ItemsSource=presets;
        LoadExample("monitor");
    }

    private void ResizePanes(object sender, SizeChangedEventArgs e)
    {
        if (ResultPanel == null) return;
        bool stack = e.NewSize.Width < 770;
        Grid.SetColumnSpan(InputPanel,stack ? 2 : 1);
        Grid.SetColumnSpan(ResultPanel,stack ? 2 : 1);
        Grid.SetColumn(ResultPanel,stack ? 0 : 1);
        Grid.SetRow(ResultPanel,stack ? 1 : 0);
        Panes.RowDefinitions[1].Height = stack ? new GridLength(1,GridUnitType.Star) : new GridLength(0);
        ResultPanel.Margin = stack ? new Thickness(0,8,0,0) : new Thickness(12,0,0,0);
        LayoutRoot.MinHeight = stack ? 735 : 485;
    }

    private void Display(string message, bool? ok=null)
    {
        Summary.Text = message;
        Banner.Background = new SolidColorBrush(ok switch {
            true => Color.FromRgb(220,244,235), false => Color.FromRgb(255,236,225), _ => Color.FromRgb(237,243,244) });
        Summary.Foreground = ok==false ? Brushes.Maroon : Brushes.DarkSlateGray;
    }

    private void ClearResult()
    {
        report = null;
        Export.IsEnabled = false;
        Outcomes.ItemsSource = null;
        Empty.Visibility = Visibility.Visible;
    }

    private void Edited(object sender, TextChangedEventArgs e)
    {
        if (replacing) return;
        SourceName.Text = source + (JsonText.Text == saved ? "" : "  (수정됨)");
        ClearResult();
        Display("편집 후 구문 검사 또는 실행을 선택하세요.");
    }

    internal bool ConfirmDiscard() => (!editing && JsonText.Text == saved) ||
        MessageBox.Show(Window.GetWindow(this),"저장하지 않은 시나리오 변경 내용을 버릴까요?",
            "시험 시나리오", MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No) == MessageBoxResult.Yes;

    private async void Replace(string name,string text, string? path=null)
    {
        replacing = true;
        try
        {
            inputPath = path;
            source = name;
            SourceName.Text = name;
            JsonText.IsUndoEnabled = false;
            JsonText.Text = text;
            saved = JsonText.Text;
            JsonText.CaretIndex = 0;
            JsonText.ScrollToHome();
        }
        finally { JsonText.IsUndoEnabled = true; replacing = false; }
        ClearResult();
        Display("실행 준비");
        await ReadTable();
    }

    private void LoadExample(string key)
    {
        using var stream = typeof(ScenarioEditor).Assembly.GetManifestResourceStream(key+".json")
            ?? throw new InvalidOperationException("예제를 찾을 수 없습니다.");
        using var reader = new StreamReader(stream);
        Replace(key switch { "servo"=>"서보 예제", "diagnostics"=>"통신 진단 예제", "modbus"=>"Modbus 예제",
            "logic"=>"조건 코일 예제", _=>"모니터 예제" }, reader.ReadToEnd());
    }

    private void Example(object sender, RoutedEventArgs e)
    {
        if (!Busy && ConfirmDiscard()) LoadExample((string)((Button)sender).Tag);
    }

    private void Open(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter="JSON (*.json)|*.json",CheckFileExists=true };
        if (Busy || dialog.ShowDialog(Window.GetWindow(this)) != true || !ConfirmDiscard()) return;
        try { Replace(dialog.SafeFileName,Scenario.Load(dialog.FileName),dialog.FileName); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException)
        { Display("열기 실패  " + ex.Message,false); }
    }

    private void Save(object sender, RoutedEventArgs e) => WriteFile(false);
    private void SaveReport(object sender, RoutedEventArgs e) => WriteFile(true);

    private void WriteFile(bool result)
    {
        if (Busy || (result && report == null)) return;
        var dialog = new SaveFileDialog { FileName=result ? "report.json" : "scenario.json",
            Filter="JSON (*.json)|*.json",DefaultExt=".json",AddExtension=true,OverwritePrompt=true };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        string path=dialog.FileName;
        try
        {
            if (result && string.Equals(inputPath,path,StringComparison.OrdinalIgnoreCase))
                throw new FormatException("결과 파일은 입력 시나리오와 다른 이름을 사용하세요.");
            string value=result ? JsonSerializer.Serialize(report,new JsonSerializerOptions { WriteIndented=true }) : JsonText.Text;
            EditorFile.Write(path,value,result);
            if (!result)
            {
                inputPath = path;
                source = Path.GetFileName(path);
                saved = JsonText.Text;
                SourceName.Text = source;
            }
            Display($"저장 완료  {Path.GetFileName(path)}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException)
        { Display("저장 실패  " + ex.Message,false); }
    }

    private void ValidateJson(object sender, RoutedEventArgs e) => Start(true);
    private void RunJson(object sender, RoutedEventArgs e) => Start(false);
    private void CancelRun(object sender, RoutedEventArgs e) => cancellation?.Cancel();
    internal Task CancelAndWait()
    {
        cancellation?.Cancel();
        return pending;
    }

    private void Start(bool validateOnly)
    {
        if (Busy) return;
        Export.IsEnabled = false;
        cancellation = new CancellationTokenSource();
        pending = Process(JsonText.Text, validateOnly, cancellation);
    }

    private async Task Process(string text, bool validateOnly, CancellationTokenSource owner)
    {
        Views.IsEnabled = TablePanel.IsEnabled = Files.IsEnabled = Validate.IsEnabled = Run.IsEnabled = false;
        Cancel.IsEnabled = JsonText.IsReadOnly = true;
        Display(validateOnly ? "구문 검사 중" : "시나리오 실행 중");
        try
        {
            if (validateOnly)
            {
                var plan = await Task.Run(() => Scenario.Validate(text),owner.Token);
                owner.Token.ThrowIfCancellationRequested();
                Display($"검사 가능   {plan.Options.Preset.ToUpperInvariant()}   {plan.Steps.GetArrayLength()}단계   판정 {plan.Checks}건",true);
                return;
            }
            var progress = new Progress<(int step, int total)>(p =>
            {
                if (cancellation == owner) Display($"실행 중   {p.step} / {p.total}단계");
            });
            var completed = await Task.Run(() => Scenario.Execute(text,cancel:owner.Token,progress:progress),owner.Token);
            owner.Token.ThrowIfCancellationRequested();
            report = completed;
            Outcomes.ItemsSource = completed.results.Select(ToRow).ToList();
            Empty.Visibility = Visibility.Collapsed;
            Display($"{(completed.ok ? "전체 일치" : "불일치 발생")}   {completed.preset.ToUpperInvariant()}   일치 {completed.passed}건   불일치 {completed.failed}건",completed.ok);
        }
        catch (OperationCanceledException) { Display("실행을 취소했습니다."); }
        catch (JsonException ex) { Display($"JSON 오류   {ex.LineNumber+1}행   바이트 위치 {ex.BytePositionInLine+1}\n{ex.Message}",false); }
        catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException or
            KeyNotFoundException or OverflowException or IOException or SocketException)
        { Display("검사 실패  "+ex.Message,false); }
        finally
        {
            Views.IsEnabled = TablePanel.IsEnabled = Files.IsEnabled = Validate.IsEnabled = Run.IsEnabled = true;
            Cancel.IsEnabled = JsonText.IsReadOnly = false;
            Export.IsEnabled = report != null;
            cancellation = null;
            owner.Dispose();
        }
    }

    private static Row ToRow(Outcome item)
    {
        static string Value(Reading reading) => reading.error ?? string.Join(", ",reading.values!);
        static string Short(string value) => value.Length <= 32 ? value : value[..30]+"...";
        string expected = Value(item.expected), actual = Value(item.actual);
        return new(item.step,item.address,Short(expected),Short(actual),item.ok ? "일치" : "불일치",
            item.elapsedMs.ToString("F1"), $"기대값  {expected}\n응답  {actual}");
    }
}
