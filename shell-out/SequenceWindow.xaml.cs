using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit.Document;
using ShellOut.Core;

namespace shell_out;

/// <summary>A step being edited.</summary>
public sealed class StepRow : Observable
{
    // For XAML, which can't mix these with the enum's own names.
    public const StepKind Script = StepKind.Script, Package = StepKind.Package, Wait = StepKind.Wait, Restart = StepKind.Restart, Copy = StepKind.Copy;

    private SequenceStep _step;
    private readonly Func<long, string?> _getPackageName;
    private string _name, _waitText, _warnText, _startIn, _destination, _folderStatus = "";
    private long _packageId;
    private bool _alwaysRun, _onlyIfNeeded;
    private int _number;

    public StepRow(SequenceStep step, Func<long, string?> getPackageName)
    {
        (_step, _getPackageName) = (step, getPackageName);
        (_name, _packageId, _alwaysRun, _waitText) = (step.Name, step.PackageId, step.AlwaysRun, step.WaitSeconds.ToString());
        (_warnText, _onlyIfNeeded) = (step.WarnMinutes.ToString(), step.OnlyIfNeeded);
        (_startIn, _destination) = (step.StartIn, step.Destination);
        Document = new(step.Script);
    }

    /// <summary>The script. Each step has its own, so undo doesn't reach into another step.</summary>
    public TextDocument Document { get; }
    public int Number { get => _number; set => Set(ref _number, value); }
    public string Name { get => _name; set { Set(ref _name, value); Notify(nameof(Title)); } }
    public long PackageId { get => _packageId; set { Set(ref _packageId, value); Notify(nameof(Title)); } }
    public string WaitText { get => _waitText; set { Set(ref _waitText, value); Notify(nameof(Title)); } }
    public string StartIn { get => _startIn; set => Set(ref _startIn, value); }
    public string Destination { get => _destination; set { Set(ref _destination, value); Notify(nameof(Detail)); } }
    public string FolderText => _step.FolderId == "" ? "No folder chosen" : $"{_step.FolderName} \u00b7 {_step.DescribeFolder()}";
    /// <summary>How far copying to the server has got, or what went wrong.</summary>
    public string FolderStatus { get => _folderStatus; set => Set(ref _folderStatus, value); }
    public string WarnText { get => _warnText; set => Set(ref _warnText, value); }
    public bool OnlyIfNeeded { get => _onlyIfNeeded; set { Set(ref _onlyIfNeeded, value); Notify(nameof(Title)); } }
    public bool AlwaysRun { get => _alwaysRun; set { Set(ref _alwaysRun, value); Notify(nameof(Detail)); } }
    public bool IsScript => _step.Kind == Script;
    public bool IsPackage => _step.Kind == Package;
    public bool IsWait => _step.Kind == Wait;
    public bool IsCopy => _step.Kind == Copy;
    public bool IsRestart => _step.Kind == Restart;
    public string Title => ToStep().GetTitle(_getPackageName(PackageId));
    public string Detail => (IsScript ? "PowerShell" : IsPackage ? "Package" : IsRestart ? "Restart" : IsCopy ? Destination.Trim() == "" ? "Files" : $"Files \u00b7 {Destination.Trim()}" : "Wait") + (AlwaysRun ? " \u00b7 always runs" : "");

    public void UseFolder(CopiedFolder folder)
    {
        _step = _step with { FolderId = folder.Id, FolderName = folder.Name, FolderFiles = folder.Files, FolderSize = folder.Size };
        Notify(nameof(FolderText));
        Notify(nameof(Title));
    }

    public SequenceStep ToStep() => _step with
    {
        Name = Name.Trim(), Script = Document.Text, PackageId = PackageId, AlwaysRun = AlwaysRun,
        WaitSeconds = int.TryParse(WaitText, out var seconds) ? seconds : 0,
        WarnMinutes = int.TryParse(WarnText, out var minutes) ? minutes : -1, OnlyIfNeeded = OnlyIfNeeded,
        StartIn = StartIn.Trim(), Destination = Destination.Trim()
    };
}

/// <summary>Adds or edits a sequence. <see cref="Sequence"/> holds the saved one if the dialog returns true.</summary>
public partial class SequenceWindow : AppWindow
{
    private static readonly (string Name, string Script)[] Examples =
    [
        ("Stop a service", "Stop-Service -Name 'ServiceName' -Force"),
        ("Start a service", "Start-Service -Name 'ServiceName'"),
        ("Run an installer and wait for it", """
            $setup = Start-Process '.\setup.exe' '/quiet' -Wait -PassThru
            exit $setup.ExitCode
            """),
        ("Close an app", "Get-Process -Name 'app' -ErrorAction SilentlyContinue | Stop-Process -Force"),
        ("Create a shortcut on everyone's desktop", """
            $shell = New-Object -ComObject WScript.Shell
            $shortcut = $shell.CreateShortcut("$env:PUBLIC\Desktop\App.lnk")
            $shortcut.TargetPath = "$env:ProgramFiles\App\app.exe"
            $shortcut.Save()
            """),
        ("Delete a file or folder", """
            $path = "$env:ProgramData\App\old"
            if (Test-Path $path) {
                Remove-Item $path -Recurse -Force
            }
            """),
        ("Set a registry value", """
            $key = 'HKLM:\SOFTWARE\App'
            if (-not (Test-Path $key)) {
                New-Item $key -Force | Out-Null
            }
            Set-ItemProperty $key -Name 'Setting' -Value 1 -Type DWord
            """)
    ];

    private readonly ServerClient _server;
    private readonly Dictionary<long, string> _packages;
    private readonly ObservableCollection<StepRow> _steps;
    private readonly DispatcherTimer _syntaxDelay = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private readonly Sequence _original;
    private CancellationTokenSource _checking = new();
    private readonly CancellationTokenSource _closing = new();
    private int _problemLine, _uploads;
    private bool _isSaving;

    public SequenceWindow(Sequence sequence, IEnumerable<Package> packages, IEnumerable<string> groups, ServerClient server)
    {
        InitializeComponent();
        _server = server;
        var choices = packages.ToArray();
        _packages = choices.ToDictionary(p => p.Id, p => p.Name);
        PackageBox.ItemsSource = choices;
        if (choices.Length == 0) PackageHint.Text = "There are no packages yet. Add one on the Deploy page first.";

        Title = sequence.Id == 0 ? "New sequence" : "Edit sequence";
        NameBox.Text = sequence.Name;
        GroupBox.ItemsSource = groups;
        GroupBox.Text = sequence.Group;
        _steps = [.. sequence.Steps.Select(CreateRow)];
        if (sequence.Id == 0 && _steps.Count == 0) _steps.Add(CreateRow(new()));
        Renumber();
        StepList.ItemsSource = _steps;
        Sequence = sequence;
        _original = Read();

        foreach (var (name, script) in Examples)
        {
            var item = new MenuItem { Header = name };
            item.Click += (_, _) => InsertExample(script);
            ExampleMenu.Items.Add(item);
        }
        _syntaxDelay.Tick += async (_, _) => await CheckSyntaxAsync();
        Editor.TextChanged += (_, _) => { OnChanged(this, new()); StartSyntaxCheck(); };
        Editor.DocumentChanged += (_, _) => StartSyntaxCheck();
        SyntaxText.MouseLeftButtonUp += (_, _) => Editor.GoToLine(_problemLine);
        StepList.SelectionChanged += (_, _) => StepList.ScrollIntoView(StepList.SelectedItem);
        StepList.SelectedIndex = 0;
    }

    public Sequence Sequence { get; private set; }

    private StepRow? Selected => StepList.SelectedItem as StepRow;

    private Sequence Read() => new(Sequence.Id, NameBox.Text.Trim(), [.. _steps.Select(s => s.ToStep())]) { Group = GroupBox.Text.Trim() };

    private bool HasChanged => Read() is var now && (now.Name != _original.Name || now.Group != _original.Group || !now.Steps.SequenceEqual(_original.Steps));

    private StepRow CreateRow(SequenceStep step)
    {
        var row = new StepRow(step, id => _packages.TryGetValue(id, out var name) ? name : null);
        row.PropertyChanged += (_, _) => ErrorText.Text = "";
        return row;
    }

    private void Renumber()
    {
        for (var i = 0; i < _steps.Count; i++) _steps[i].Number = i + 1;
    }

    private void OnChanged(object sender, RoutedEventArgs e) => ErrorText.Text = "";

    private void OnOpenMenu(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        (button.ContextMenu!.PlacementTarget, button.ContextMenu.Placement) = (button, PlacementMode.Bottom);
        button.ContextMenu.IsOpen = true;
    }

    private void OnAddStep(object sender, RoutedEventArgs e)
    {
        var row = CreateRow(new() { Kind = (StepKind)((MenuItem)sender).Tag });
        _steps.Insert(StepList.SelectedIndex + 1, row);
        Renumber();
        StepList.SelectedItem = row;
        // After the menu has closed and the fields are showing.
        Dispatcher.BeginInvoke(() => (row.IsScript ? Editor : row.IsPackage ? PackageBox : row.IsRestart ? WarnBox : row.IsCopy ? FolderButton : (Control)WaitBox).Focus(), DispatcherPriority.Input);
    }

    private async void OnChooseFolder(object sender, RoutedEventArgs e)
    {
        if (Selected is not { IsCopy: true } row) return;
        var dialog = new Microsoft.Win32.OpenFolderDialog();
        if (dialog.ShowDialog(this) == true) await UploadFolderAsync(row, dialog.FolderName);
    }

    /// <summary>The server gets its own copy right away, so the sequence can't be saved without it.</summary>
    private async Task UploadFolderAsync(StepRow row, string path)
    {
        _uploads++;
        FolderButton.IsEnabled = SaveButton.IsEnabled = false;
        row.FolderStatus = "Copying to the server\u2026";
        try
        {
            var progress = new Progress<double>(f => { if (_uploads > 0) row.FolderStatus = $"Copying to the server: {f:P0}"; });
            row.UseFolder(await _server.UploadFolderAsync(path, progress, _closing.Token));
            row.FolderStatus = "";
        }
        catch (ServerException ex)
        {
            row.FolderStatus = ex.Message;
        }
        catch (OperationCanceledException)
        {
            // The window was closed.
        }
        finally
        {
            _uploads--;
            FolderButton.IsEnabled = SaveButton.IsEnabled = _uploads == 0 && !_isSaving;
        }
    }

    private void OnRemoveStep(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } row) return;
        if (row.IsScript && row.Document.Text.Trim() != ""
            && !MessageWindow.Ask(this, $"Remove \"{row.Title}\"?", "Its script will be removed from this sequence.", "Remove")) return;
        var index = StepList.SelectedIndex;
        _steps.RemoveAt(index);
        Renumber();
        StepList.SelectedIndex = Math.Min(index, _steps.Count - 1);
        ErrorText.Text = "";
    }

    private void OnMoveUp(object sender, RoutedEventArgs e) => Move(-1);

    private void OnMoveDown(object sender, RoutedEventArgs e) => Move(1);

    private void Move(int by)
    {
        var index = StepList.SelectedIndex;
        if (index < 0 || index + by < 0 || index + by >= _steps.Count) return;
        _steps.Move(index, index + by);
        Renumber();
        StepList.ScrollIntoView(StepList.SelectedItem);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (Keyboard.Modifiers == ModifierKeys.Alt && (key is Key.Up or Key.Down))
        {
            Move(key == Key.Up ? -1 : 1);
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && key == Key.S)
        {
            OnSave(this, e);
            e.Handled = true;
        }
    }

    private void InsertExample(string script)
    {
        script = script.ReplaceLineEndings("\r\n");
        // On its own line, if there's something on this one.
        var line = Editor.Document.GetLineByOffset(Editor.CaretOffset);
        var isBlank = Editor.Document.GetText(line).Trim() == "";
        var offset = isBlank ? line.Offset : line.EndOffset;
        Editor.Document.Replace(offset, isBlank ? line.Length : 0, isBlank ? script : "\r\n" + script);
        Editor.Focus();
    }

    private void StartSyntaxCheck()
    {
        _checking.Cancel();
        _syntaxDelay.Stop();
        ShowProblem("", 0);
        if (Selected is { IsScript: true }) _syntaxDelay.Start();
    }

    private async Task CheckSyntaxAsync()
    {
        _syntaxDelay.Stop();
        _checking = new();
        var cancel = _checking.Token;
        try
        {
            var problem = await ScriptSyntax.CheckAsync(Editor.Text, cancel);
            if (!cancel.IsCancellationRequested) ShowProblem(problem is null ? "" : $"Line {problem.Line}: {problem.Message}", problem?.Line ?? 0);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            // The script changed, or this PC doesn't allow the check. It's only a convenience.
        }
    }

    private void ShowProblem(string text, int line)
    {
        (SyntaxText.Text, _problemLine) = (text, line);
        SyntaxText.ToolTip = text == "" ? null : text;
        SyntaxText.Cursor = line > 0 ? Cursors.Hand : null;
        SyntaxText.SetResourceReference(TextBlock.ForegroundProperty, "Bad");
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        if (_isSaving || _uploads > 0) return;
        var sequence = Read();
        if (sequence.GetProblem() is { } problem)
        {
            ErrorText.Text = problem;
            var bad = sequence.Steps.ToList().FindIndex(s => s.GetProblem() is not null);
            if (sequence.Name == "") NameBox.Focus();
            else if (bad >= 0) StepList.SelectedIndex = bad;
            return;
        }
        (_isSaving, SaveButton.IsEnabled) = (true, false);
        try
        {
            Sequence = await _server.SaveSequenceAsync(sequence);
            if (IsVisible) DialogResult = true;
        }
        catch (ServerException ex)
        {
            ErrorText.Text = ex.Message;
            (_isSaving, SaveButton.IsEnabled) = (false, true);
        }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (DialogResult == true || !HasChanged) return;
        e.Cancel = !MessageWindow.Ask(this, "Close without saving?", "Your changes to this sequence will be lost.", "Close without saving");
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _syntaxDelay.Stop();
        _checking.Cancel();
        _closing.Cancel();
    }
}
