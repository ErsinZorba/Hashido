using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Apfs.Windows;
using Apfs.Windows.Tray;
using Microsoft.Win32;

namespace Apfs.Tray.Ui;

/// <summary>
/// Kurtarma penceresi (1.9.8): <see cref="RecoveryFlow"/>'un sayfalarını çizer (disk ve hedef → okunuyor → ne kopyalansın → kopyalanıyor → sonuç). Kalıcı
/// değil ve görev çubuğunda: iş saatler sürebilir. Sayfa yalnız yapısı değişince yeniden kurulur, yazılar ve ilerleme yerinde güncellenir (klavye odağı
/// kaybolmasın).
/// </summary>
internal sealed class RecoveryWindow : DialogWindow
{
    private static RecoveryWindow? _current;

    private readonly RecoveryFlow _flow;
    private string _page = "";
    private Action _update = () => { };
    private bool _mayClose, _asking;

    public static void Show(RecoveryFlow flow)
    {
        if (_current is { IsClosed: false } open)
        {
            if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
            open.Activate();
            return;
        }
        _current = new RecoveryWindow(flow);
        _ = _current.PresentAsync();
    }

    private RecoveryWindow(RecoveryFlow flow) : base(WinText.U("Recovery.Title"), owner: null, modal: false, topmost: false)
    {
        _flow = flow;
        ContentWidth = 480;
        ResizeMode = ResizeMode.CanMinimize;
        flow.WindowOpen = true;
        flow.Changed += OnChanged;
        Closed += (_, _) =>
        {
            flow.Changed -= OnChanged;
            flow.WindowOpen = false;
        };
        Closing += (_, e) =>
        {
            if (_mayClose) return;
            if (!flow.Active) { _ = flow.MayCloseAsync(this); return; } // sormaz, sonucu ya da seçimi bırakır
            e.Cancel = true;
            if (!_asking) UiKit.Later(AskToClose);
        };
        OnChanged();
    }

    private async void AskToClose()
    {
        _asking = true;
        try
        {
            if (!await _flow.MayCloseAsync(this)) return;
            _mayClose = true;
            Close();
        }
        finally { _asking = false; }
    }

    private void OnChanged()
    {
        string page = _flow.Step switch
        {
            RecoveryStep.Choose => "choose|" + string.Join("|", _flow.Disks ?? []) + (_flow.Disks is null),
            RecoveryStep.Decide => "decide|" + string.Join("|", _flow.Volumes.Select(v => v.Volume)) + _flow.ScanOffer,
            RecoveryStep.Done => "done",
            _ => "working",
        };
        bool rebuilt = page != _page;
        if (rebuilt)
        {
            _page = page;
            switch (_flow.Step)
            {
                case RecoveryStep.Choose: BuildChoose(); break;
                case RecoveryStep.Decide: BuildDecide(); break;
                case RecoveryStep.Done: BuildDone(); break;
                default: BuildWorking(); break;
            }
        }
        _update();
        if (rebuilt || _flow.Step is RecoveryStep.Choose or RecoveryStep.Decide) Refit();
    }

    // ---------------- Sayfalar ----------------

    private void BuildChoose()
    {
        var body = new StackPanel();
        body.Children.Add(UiKit.Heading(WinText.U("Recovery.Title"), 20));
        body.Children.Add(UiKit.Margin(UiKit.Text(WinText.U("Recovery.Intro"), 13, Role.InkSoft), 0, 8, 0, 0));
        body.Children.Add(Section(WinText.U("Recovery.ChooseDisk")));
        var disks = new List<(string Id, RadioButton Button)>();
        if (_flow.Disks is null) body.Children.Add(UiKit.Text(WinText.U("Action.Rescanning"), role: Role.InkSoft));
        else if (_flow.Disks.Count == 0) body.Children.Add(UiKit.Text(WinText.U("Recovery.NoDisks"), role: Role.InkSoft));
        foreach (var d in _flow.Disks ?? [])
        {
            var content = new StackPanel();
            content.Children.Add(new TextBlock { Text = d.Description, TextWrapping = TextWrapping.Wrap });
            if (!d.Recognized) content.Children.Add(UiKit.Text(WinText.U("Recovery.Unrecognized"), 12, Role.InkSoft));
            var b = new RadioButton { Content = content, GroupName = "RecoveryDisk", Margin = new Thickness(0, disks.Count > 0 ? 6 : 0, 0, 0) };
            AutomationProperties.SetName(b, d.Description);
            b.Checked += async (_, _) => await _flow.SelectDiskAsync(d.Id);
            disks.Add((d.Id, b));
            body.Children.Add(b);
        }
        body.Children.Add(Section(WinText.U("Recovery.ChooseTarget")));
        var target = TargetRow();
        body.Children.Add(target.Row);
        var problem = Problem();
        body.Children.Add(problem);
        var close = Button(WinText.U("Action.Close"), ButtonKind.Secondary, Close);
        var start = Button(WinText.U("Action.StartRecovery"), ButtonKind.Accent, async () => await _flow.StartAsync());
        Layout(body, close, start);
        _update = () =>
        {
            foreach (var (id, b) in disks) b.IsChecked = id == _flow.DiskId;
            target.Update();
            ShowProblem(problem);
            start.IsEnabled = _flow.CanStart;
        };
    }

    private void BuildWorking()
    {
        var body = new StackPanel();
        body.Children.Add(UiKit.Heading(WinText.U("Recovery.Title"), 20));
        var status = UiKit.Text("");
        body.Children.Add(UiKit.Margin(status, 0, 14, 0, 0));
        var bar = new ProgressBar { Minimum = 0, Maximum = 1, Margin = new Thickness(0, 12, 0, 0) };
        body.Children.Add(bar);
        var remaining = UiKit.Text(" ", 12, Role.InkSoft); // boşken de yer tutar: pencere boyu oynamasın
        body.Children.Add(UiKit.Margin(remaining, 0, 8, 0, 0));
        var stop = Button(WinText.U("Action.StopRecovery"), ButtonKind.Secondary, async () => await _flow.StopAsync());
        Layout(body, stop);
        _update = () =>
        {
            status.Text = _flow.Status;
            bar.IsIndeterminate = _flow.Fraction is null && !Offscreen;
            bar.Value = _flow.Fraction ?? 0;
            remaining.Text = _flow.Remaining ?? " ";
            AutomationProperties.SetName(bar, _flow.Status);
        };
    }

    private void BuildDecide()
    {
        var body = new StackPanel();
        var boxes = new List<(int Index, CheckBox Box)>();
        body.Children.Add(UiKit.Heading(WinText.U("Recovery.Volumes"), 20));
        for (int i = 0; i < _flow.Volumes.Count; i++)
        {
            int index = i;
            var v = _flow.Volumes[i];
            var content = new StackPanel();
            content.Children.Add(new TextBlock { Text = v.Title, TextWrapping = TextWrapping.Wrap });
            if (v.Note is { } note) content.Children.Add(UiKit.Text(note, 12, Role.InkSoft));
            var box = new CheckBox { Content = content, IsEnabled = v.CanCopy, Margin = new Thickness(0, i == 0 ? 12 : 6, 0, 0) };
            AutomationProperties.SetName(box, v.Title);
            if (v.Note is not null) AutomationProperties.SetHelpText(box, v.Note);
            box.Click += (_, _) => _flow.SelectVolume(index, box.IsChecked == true);
            boxes.Add((i, box));
            body.Children.Add(box);
        }
        var problem = Problem();
        body.Children.Add(problem);
        if (_flow.ScanOffer is { } offer)
        {
            var scan = new ActionButton(WinText.U("Action.ScanWholeDisk")) { HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
            scan.Invoked += async () => await _flow.ScanAsync();
            var inside = new StackPanel();
            inside.Children.Add(UiKit.Text(offer, 13));
            inside.Children.Add(scan);
            var card = new Border { Child = inside, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(0, 14, 0, 0) };
            card.SetResourceReference(Border.BackgroundProperty, "CardBackgroundFillColorDefaultBrush");
            card.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
            body.Children.Add(card);
        }
        body.Children.Add(Section(WinText.U("Recovery.ChooseTarget")));
        var target = TargetRow();
        body.Children.Add(target.Row);
        var cancel = Button(WinText.U("Action.Cancel"), ButtonKind.Secondary, async () => await _flow.StopAsync());
        var copy = Button(WinText.U("Action.CopyFiles"), ButtonKind.Accent, async () => await _flow.CopyAsync());
        Layout(body, cancel, copy);
        _update = () =>
        {
            foreach (var (i, box) in boxes) box.IsChecked = _flow.Volumes[i].Selected;
            target.Update();
            ShowProblem(problem);
            copy.IsEnabled = _flow.CanCopy;
        };
    }

    private void BuildDone()
    {
        var body = new StackPanel();
        body.Children.Add(UiKit.Heading(_flow.Completed ? WinText.U("Recovery.DoneHeading") : WinText.U("Recovery.StoppedHeading"), 20));
        for (int i = 0; i < _flow.ResultLines.Count; i++) body.Children.Add(UiKit.Margin(UiKit.Text(_flow.ResultLines[i]), 0, i == 0 ? 12 : 4, 0, 0));
        body.Children.Add(UiKit.Margin(UiKit.Text(WinText.U("Recovery.ReportWarning"), 12, Role.InkSoft), 0, 14, 0, 0));
        body.Children.Add(UiKit.Margin(UiKit.Text(_flow.Result!.Folder, 12, Role.InkSoft), 0, 10, 0, 0));
        var report = Button(WinText.U("Action.OpenReport"), ButtonKind.Secondary, _flow.OpenReport);
        report.IsEnabled = _flow.Result.Report.Length > 0;
        var folder = Button(WinText.U("Action.OpenFolder"), ButtonKind.Secondary, _flow.OpenFolder);
        var close = Button(WinText.U("Action.Close"), ButtonKind.Accent, Close);
        Layout(body, report, folder, close);
        _update = () => { };
    }

    // ---------------- Parçalar ----------------

    private static TextBlock Section(string text) => UiKit.Margin(UiKit.Heading(text, 16), 0, 18, 0, 6);

    private static TextBlock Problem()
    {
        var t = UiKit.Margin(UiKit.Text("", role: Role.Alert), 0, 12, 0, 0);
        t.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(t, AutomationLiveSetting.Assertive);
        return t;
    }

    private void ShowProblem(TextBlock line)
    {
        line.Text = _flow.Problem ?? "";
        line.Visibility = UiKit.Vis(_flow.Problem is not null);
    }

    /// <summary>Hedef klasör ve onu seçtiren düğme.</summary>
    private (FrameworkElement Row, Action Update) TargetRow()
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var path = UiKit.Text("");
        path.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(path);
        var choose = Button(WinText.U("Action.ChooseFolder"), ButtonKind.Secondary, ChooseTarget);
        choose.Margin = new Thickness(12, 0, 0, 0);
        choose.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(choose, 1);
        row.Children.Add(choose);
        return (row, () =>
        {
            path.Text = _flow.Target ?? WinText.U("Recovery.NoTarget");
            path.Foreground = Look.Brush(_flow.Target is null ? Role.InkSoft : Role.Ink);
        });
    }

    private async void ChooseTarget()
    {
        var dialog = new OpenFolderDialog { Title = WinText.U("Recovery.ChooseTarget"), InitialDirectory = _flow.Target ?? "" };
        if (AppController.Modal(() => dialog.ShowDialog(this)) == true) await _flow.SetTargetAsync(dialog.FolderName);
    }
}
