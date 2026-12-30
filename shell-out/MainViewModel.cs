using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using ShellOut.Core;

namespace shell_out;

public enum StepState { Pending, Active, Done, Failed }

public enum Outcome { None, Success, Warning, Failure }

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        Notify(name);
    }

    protected void Notify(string? name) => PropertyChanged?.Invoke(this, new(name));
}

public sealed class DeployStep(string name) : Observable
{
    private StepState _state;
    private string _detail = "";

    public string Name { get; } = name;
    public StepState State { get => _state; set => Set(ref _state, value); }
    public string Detail { get => _detail; set => Set(ref _detail, value); }
}

public sealed class MainViewModel : Observable
{
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Stopwatch _stageTime = new();
    private CancellationTokenSource? _cancel;
    private DeployStage _stage;
    private string _msiPath = "", _computer = "", _extraArguments = "", _message = "";
    private string? _logPath;
    private Outcome _outcome;
    private bool _isRunning;

    public MainViewModel() => _clock.Tick += (_, _) => ShowElapsed();

    /// <summary>In the same order as <see cref="DeployStage"/>.</summary>
    public DeployStep[] Steps { get; } =
        [new("Connect to PC"), new("Copy installer"), new("Install"), new("Clean up")];

    public string MsiPath { get => _msiPath; set { Set(ref _msiPath, value); Notify(nameof(CanDeploy)); } }
    public string Computer { get => _computer; set { Set(ref _computer, value); Notify(nameof(CanDeploy)); } }
    public string ExtraArguments { get => _extraArguments; set => Set(ref _extraArguments, value); }

    public Outcome Outcome { get => _outcome; private set => Set(ref _outcome, value); }
    public string Message { get => _message; private set => Set(ref _message, value); }
    public string? LogPath { get => _logPath; private set => Set(ref _logPath, value); }

    public bool IsRunning
    {
        get => _isRunning;
        private set { Set(ref _isRunning, value); Notify(nameof(IsIdle)); Notify(nameof(CanDeploy)); }
    }

    public bool IsIdle => !IsRunning;
    public bool CanDeploy => IsIdle && MsiPath.Trim() != "" && Computer.Trim() != "";

    public void Cancel() => _cancel?.Cancel();

    public async Task DeployAsync()
    {
        if (!CanDeploy) return;

        foreach (var step in Steps) (step.State, step.Detail) = (StepState.Pending, "");
        (Outcome, Message, LogPath) = (Outcome.None, "", null);
        IsRunning = true;
        EnterStage(DeployStage.Connect);

        using var cancel = _cancel = new CancellationTokenSource();
        try
        {
            var request = new DeployRequest(Computer.Trim(), MsiPath.Trim().Trim('"'))
            {
                ExtraArguments = ExtraArguments.Trim()
            };
            var result = await Deployer.DeployAsync(request, new Progress<DeployProgress>(OnProgress), cancel.Token);

            foreach (var step in Steps) step.State = StepState.Done;
            if (!result.Success) Steps[(int)DeployStage.Install].State = StepState.Failed;

            LogPath = result.LogPath;
            Message = $"{result.Summary.Trim()} (Exit code {result.ExitCode})"
                + (result.Warning is null ? "" : $"\n{result.Warning}");
            Outcome = !result.Success ? Outcome.Failure
                : result.RebootRequired || result.Warning is not null ? Outcome.Warning
                : Outcome.Success;
        }
        catch (OperationCanceledException)
        {
            Steps[(int)_stage].State = StepState.Pending;
            Message = "Cancelled. Nothing was installed.";
            Outcome = Outcome.Warning;
        }
        catch (Exception ex)
        {
            Steps[(int)_stage].State = StepState.Failed;
            Message = ex.Message;
            Outcome = Outcome.Failure;
        }
        finally
        {
            _cancel = null;
            _clock.Stop();
            IsRunning = false;
        }
    }

    private void OnProgress(DeployProgress progress)
    {
        // Progress is queued to the UI thread, so a late report can arrive after we finish.
        if (!IsRunning) return;
        if (progress.Stage != _stage) EnterStage(progress.Stage);
        if (progress.Fraction is { } fraction) Steps[(int)_stage].Detail = $"{fraction:P0}";
    }

    private void EnterStage(DeployStage stage)
    {
        for (var i = 0; i < (int)stage; i++) Steps[i].State = StepState.Done;
        _stage = stage;
        Steps[(int)stage].State = StepState.Active;
        _stageTime.Restart();
        _clock.Start();
    }

    private void ShowElapsed()
    {
        if (_stage == DeployStage.Install) Steps[(int)_stage].Detail = $@"{_stageTime.Elapsed:m\:ss}";
    }
}
