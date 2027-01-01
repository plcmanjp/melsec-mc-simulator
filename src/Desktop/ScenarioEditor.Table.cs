using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using McSimulator.Scenarios;

namespace McSimulator.Desktop;

public partial class ScenarioEditor
{
    private readonly Dictionary<string,string> presets = new()
    {
        ["q"]="MELSEC-Q", ["iqr"]="iQ-R 확장", ["iqr-compat"]="iQ-R (Q 호환)",
        ["qd77ms4"]="QD77MS4", ["rd77ms2"]="RD77MS2", ["modbus-tcp"]="Modbus TCP (Unit 1)"
    };
    private JsonObject document = new();
    private JsonArray Items => document["steps"]!.AsArray();
    private bool syncing, editing;
    private int editIndex;
    private bool adding;
    private readonly Dictionary<string,(string Choice,string Time)> inputs = new();
    private string previousKind="";
    private bool ModbusPreset => PresetBox.SelectedValue is "modbus-tcp";
    private string Kind => Operation.SelectedValue as string ?? "";
    private string SelectedChoice => Choice.SelectedValue as string ?? "";

    private void ShowView(bool table)
    {
        JsonText.Visibility = table ? Visibility.Collapsed : Visibility.Visible;
        TablePanel.Visibility = table ? Visibility.Visible : Visibility.Collapsed;
        TableButton.IsEnabled = !table;
        JsonButton.IsEnabled = table;
    }

    private void ShowRows(int index)
    {
        syncing = true;
        try
        {
            PresetBox.SelectedValue = document["preset"]!.GetValue<string>().ToLowerInvariant();
            Steps.ItemsSource = Items.Select((step,i) =>
            {
                var f = StepFields.Decode(step!.AsObject());
                string value = f.Kind=="failCoil" && f.Address.Length==0 ? "해제" : f.Value;
                if (f.Block.Length>0) value += $" (차단 {f.Block})";
                return new { Step=i+1, Action=StepFields.Labels[f.Kind], f.Address, Value=value, f.Milliseconds, Detail=$"{f.Address}   {value}" };
            }).ToList();
            NoSteps.Visibility = Items.Count==0 ? Visibility.Visible : Visibility.Collapsed;
            Steps.SelectedIndex = Math.Min(index,Items.Count-1);
            if (Steps.SelectedItem != null) Steps.ScrollIntoView(Steps.SelectedItem);
        }
        finally { syncing=false; }
    }

    private static bool IsInputError(Exception ex) => ex is JsonException or FormatException or ArgumentException
        or InvalidOperationException or KeyNotFoundException or OverflowException;

    private async Task ReadTable()
    {
        string text=JsonText.Text;
        try
        {
            await Scenario.Validate(text,draft:true);
            if (text!=JsonText.Text || Busy || editing) return;
            document = JsonNode.Parse(text)!.AsObject();
            ShowRows(0);
            ShowView(true);
        }
        catch (Exception e) when (IsInputError(e))
        {
            ShowView(false);
            Display("표로 열 수 없습니다. JSON을 확인하세요.\n"+e.Message,false);
        }
    }

    private async void TableView(object sender, RoutedEventArgs e) => await ReadTable();
    private void JsonView(object sender,RoutedEventArgs e) => ShowView(false);
    private void NewTable(object sender,RoutedEventArgs e)
    {
        if (!Busy && ConfirmDiscard()) Replace("새 시나리오","""{"preset":"q","steps":[]}""");
    }

    private async Task<bool> CommitTable(JsonObject candidate,int index)
    {
        if (JsonNode.DeepEquals(candidate,document)) return true;
        try
        {
            string json=StepFields.Serialize(candidate);
            await Scenario.Validate(json,draft:true);
            document = candidate;
            JsonText.Text = json;
            ShowRows(index);
            return true;
        }
        catch (Exception e) when (IsInputError(e))
        {
            Display("변경을 적용하지 않았습니다.\n"+e.Message,false);
            return false;
        }
    }

    private async void ChangePreset(object sender,SelectionChangedEventArgs e)
    {
        if (syncing || editing || Busy || PresetBox.SelectedValue is not string preset) return;
        var next = document.DeepClone().AsObject();
        next["preset"]=preset;
        if (!await CommitTable(next,Steps.SelectedIndex)) ShowRows(Steps.SelectedIndex);
    }

    private void AddStep(object sender,RoutedEventArgs e) => BeginEdit(true);
    private void EditStep(object sender,RoutedEventArgs e) => BeginEdit(false);
    private void DoubleClickStep(object sender,MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject element &&
            ItemsControl.ContainerFromElement(Steps,element) is DataGridRow) BeginEdit(false);
    }

    private void BeginEdit(bool add)
    {
        if (Busy || editing || (!add && Steps.SelectedIndex<0)) return;
        adding = add;
        editIndex = add ? (Steps.SelectedIndex<0 ? Items.Count : Steps.SelectedIndex+1) : Steps.SelectedIndex;
        bool servo = PresetBox.SelectedValue is "qd77ms4" or "rd77ms2";
        var row = add ? (servo ? new StepFields("mode","","on") : new StepFields("set",ModbusPreset ? "coil:10" : "D100","1"))
            : StepFields.Decode(Items[editIndex]!.AsObject());
        previousKind="";
        inputs.Clear();
        SetEditing(true);
        StepTitle.Text = $"{editIndex+1}단계 {(add ? "추가" : "수정")}";
        Operation.ItemsSource = StepFields.Labels.Where(p=>ModbusPreset
            ? p.Key is "set" or "expect" or "error" or "wait" or "clear" or "failCoil"
            : servo ? p.Key is not ("set" or "clear" or "demo" or "failCoil" or "coil" or "scan")
            : p.Key is not ("mode" or "failCoil")).ToList();
        Operation.SelectedValue = row.Kind;
        StepAddress.Text = row.Address;
        StepValue.Text = row.Value;
        StepBlock.Text = row.Block;
        if (Choice.Visibility==Visibility.Visible) Choice.SelectedValue=row.Value;
        StepTime.Text = row.Milliseconds;
        StepPanel.ScrollToHome();
    }

    private void SetEditing(bool value)
    {
        editing = value;
        Views.IsEnabled = Files.IsEnabled = Run.IsEnabled = Validate.IsEnabled = !value;
        Export.IsEnabled = !value && report!=null;
        StepPanel.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        TablePanel.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OperationChanged(object sender,SelectionChangedEventArgs e)
    {
        if (Kind=="") return;
        if (previousKind!="") inputs[previousKind]=(SelectedChoice,StepTime.Text);
        previousKind=Kind;
        var choices = Kind switch
        {
            "error" when ModbusPreset => new Dictionary<string,string> { ["modbus_04"]="Modbus 예외 04" },
            "error" => new Dictionary<string,string> { ["timeout"]="시간 초과",["disconnect"]="연결 종료",
                ["bad_length"]="잘못된 응답 길이",["end_code_0051"]="MC 오류 0051" },
            "fault" => new Dictionary<string,string> { ["None"]="정상 응답",["Delay"]="응답 지연",
                ["Drop"]="응답 누락",["Disconnect"]="연결 종료",["Split"]="응답 분할",
                ["BadLength"]="잘못된 응답 길이",["EndCode"]="MC 오류 0051" },
            "mode" => new Dictionary<string,string> { ["on"]="켜짐",["off"]="꺼짐",["toggle"]="2초마다 전환" },
            "demo" => new Dictionary<string,string> { ["true"]="사용",["false"]="해제" },
            _ => null
        };
        AddressPanel.Visibility = Kind is "set" or "expect" or "error" or "failCoil" or "coil" ? Visibility.Visible : Visibility.Collapsed;
        BlockPanel.Visibility = Kind=="coil" ? Visibility.Visible : Visibility.Collapsed;
        ValuePanel.Visibility = Kind is "wait" or "scan" or "clear" or "failCoil" ? Visibility.Collapsed : Visibility.Visible;
        StepValue.Visibility = choices==null ? Visibility.Visible : Visibility.Collapsed;
        Choice.Visibility = choices==null ? Visibility.Collapsed : Visibility.Visible;
        ValueLabel.Content = Kind=="expect" ? "기대값" : Kind=="set" ? "설정값" : "조건";
        Choice.ItemsSource=choices;
        if (choices!=null) Choice.SelectedIndex=0;
        if (inputs.TryGetValue(Kind,out var cached))
        {
            if (choices!=null) Choice.SelectedValue=cached.Choice;
            StepTime.Text=cached.Time;
        }
        else StepTime.Text=Kind is "wait" or "scan" ? "500" : "";
        StepHint.Text=Kind switch
        {
            "set" when ModbusPreset => "주소와 값은 같은 순서로 쉼표로 나눕니다. 예를 들어 coil:10, holding:0에 1, 42를 입력합니다.",
            "failCoil" => "예를 들어 coil:10을 입력합니다. 주소가 비어 있으면 기존 실패 설정을 해제합니다.",
            "set" => "여러 주소와 값은 같은 순서로 쉼표로 나눕니다. 예를 들어 D100, M10에 42, 1을 입력합니다.",
            "expect" => "시작 주소부터 연속된 기대값을 쉼표로 나눕니다. 비트는 0 또는 1을 입력하세요.",
            "error" => "한 점을 읽어 지정한 오류를 확인합니다. 응답 제한은 50~30000ms입니다.",
            "fault" => "정상 응답을 다시 지정할 때까지 이후 읽기에 적용합니다.",
            "clear" => "이 시험의 메모리 값과 조건 코일, 타이머를 지웁니다.",
            "coil" => "출력 M10, 조건 X0 & !X1, 차단 X2처럼 입력하세요. !는 반전, &는 모두, |는 하나 이상입니다. 차단되면 즉시 꺼지고 시간이 초기화됩니다.",
            "scan" => "조건 코일의 가상 시간을 1~60000ms 진행합니다. 대기 단계는 가상 시간을 바꾸지 않습니다.",
            "wait" => "다음 단계까지 1~60000ms 기다립니다.",
            _ => "이 시험 내에서만 적용합니다."
        };
        UpdateTime();
    }

    private void ChoiceChanged(object sender,SelectionChangedEventArgs e) => UpdateTime();
    private void UpdateTime()
    {
        bool enabled=Kind is "wait" or "expect" or "error" or "coil" or "scan" || Kind=="fault" && SelectedChoice=="Delay";
        TimePanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        TimeLabel.Content = Kind=="wait" ? "대기 시간(ms)" :
            Kind=="coil" ? "켜짐 지연(ms, 기본 0)" : Kind=="scan" ? "진행 시간(ms)" :
            Kind=="fault" ? "지연 시간(ms, 비우면 현재 설정 유지)" : "응답 제한(ms, 기본 1500)";
    }

    private void DiscardStep(object sender,RoutedEventArgs e)
    {
        SetEditing(false);
        Display("단계 편집을 취소했습니다.");
    }

    private async void ApplyStep(object sender,RoutedEventArgs e)
    {
        try
        {
            var next=document.DeepClone().AsObject();
            var steps=next["steps"]!.AsArray();
            string value=Choice.Visibility==Visibility.Visible ? SelectedChoice : StepValue.Text;
            var fields=new StepFields(Kind,StepAddress.Text,value,StepTime.Text.Trim(),Kind=="coil" ? StepBlock.Text : "");
            if (adding) steps.Insert(editIndex,fields.Encode(ModbusPreset));
            else
            {
                var original=steps[editIndex]!.AsObject();
                if (fields==StepFields.Decode(original)) { SetEditing(false); return; }
                if (original.ContainsKey("id") && Kind is "expect" or "error" or "wait")
                    throw new FormatException("이 단계는 id를 지원하지 않습니다. JSON 보기에서 id를 먼저 확인하세요.");
                steps[editIndex]=fields.Encode(ModbusPreset,original);
            }
            if (await CommitTable(next,editIndex)) SetEditing(false);
        }
        catch (Exception ex) when (IsInputError(ex)) { Display(ex.Message,false); }
    }

    private void MoveUp(object sender,RoutedEventArgs e) => ChangeRows(-1);
    private void MoveDown(object sender,RoutedEventArgs e) => ChangeRows(1);
    private void DuplicateStep(object sender,RoutedEventArgs e) => ChangeRows(2);
    private void RemoveStep(object sender,RoutedEventArgs e) => ChangeRows(0);

    private async void ChangeRows(int action)
    {
        int index=Steps.SelectedIndex;
        if (index<0 || Busy || editing) return;
        var next=document.DeepClone().AsObject();
        var steps=next["steps"]!.AsArray();
        var row=steps[index]!;
        if (action==2)
        {
            steps.Insert(++index,row.DeepClone());
        }
        else
        {
            if (action==0 && MessageBox.Show(Window.GetWindow(this),$"{index+1}단계를 삭제할까요?",
                "단계 삭제",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes) return;
            if (index+action<0 || index+action>=steps.Count) return;
            steps.RemoveAt(index);
            index+=action;
            if (action!=0) steps.Insert(index,row);
        }
        await CommitTable(next,index);
    }
}
