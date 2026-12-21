using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlintOS.Manager.App.Services;
using FlintOS.Manager.Core.Models;
using FlintOS.Manager.Core.Services;

namespace FlintOS.Manager.App.ViewModels;

public sealed record RemoteCalcHistoryItem(
    string Timestamp,
    string Expression,
    string Output,
    string Alternate,
    bool HasAlternate,
    string MetaText,
    bool IsError);

public sealed partial class RemoteCalcViewModel : PageViewModelBase
{
    private readonly IDeviceManagerService _deviceManager;
    private readonly IOperationLogService _log;

    public override string PageKey => "calc";
    public LocalizationService L { get; }
    public Func<string, Func<IProgress<FlashOperationProgress>, CancellationToken, Task>, Task>? RunOperation { get; set; }

    public ObservableCollection<string> AngleModes { get; } = new();
    public ObservableCollection<RemoteCalcHistoryItem> History { get; } = new();

    [ObservableProperty] private DeviceDescriptor? _device;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isEvaluating;
    [ObservableProperty] private string _expression = string.Empty;
    [ObservableProperty] private bool _approximate;
    [ObservableProperty] private int _angleModeIndex;

    public bool HasRemoteCalcDevice => Device?.HasCapability(DeviceCapabilities.RemoteCalc) == true;
    public bool HasHistory => History.Count > 0;
    public bool CanEvaluate => HasRemoteCalcDevice && !IsBusy && !IsEvaluating && !string.IsNullOrWhiteSpace(Expression);
    public bool CanAbort => HasRemoteCalcDevice && IsEvaluating;

    public RemoteCalcViewModel(IDeviceManagerService deviceManager, IOperationLogService log, LocalizationService loc)
    {
        _deviceManager = deviceManager;
        _log = log;
        L = loc;
        History.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasHistory));
        RebuildAngleModes();
    }

    private void RebuildAngleModes()
    {
        int prev = AngleModeIndex;
        AngleModes.Clear();
        AngleModes.Add(L.AngleAuto);
        AngleModes.Add(L.AngleDeg);
        AngleModes.Add(L.AngleRad);
        AngleModeIndex = Math.Clamp(prev, 0, Math.Max(0, AngleModes.Count - 1));
    }

    public void SetDevice(DeviceDescriptor? device)
    {
        Device = device;
        OnPropertyChanged(nameof(HasRemoteCalcDevice));
        OnPropertyChanged(nameof(CanEvaluate));
        OnPropertyChanged(nameof(CanAbort));
    }

    public void RefreshLocalizedText()
    {
        RebuildAngleModes();
        OnPropertyChanged(nameof(HasRemoteCalcDevice));
    }

    partial void OnIsBusyChanged(bool value) => OnPropertyChanged(nameof(CanEvaluate));

    partial void OnIsEvaluatingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanEvaluate));
        OnPropertyChanged(nameof(CanAbort));
    }

    partial void OnExpressionChanged(string value) => OnPropertyChanged(nameof(CanEvaluate));

    [RelayCommand]
    private async Task EvaluateAsync()
    {
        if (!CanEvaluate || Device is null || RunOperation is null) return;
        var backend = _deviceManager.GetBackend(Device);
        if (backend is null) return;

        string expr = Expression.Trim();
        bool? overrideDeg = AngleModeIndex switch
        {
            1 => true,
            2 => false,
            _ => null,
        };
        var req = new RemoteCalcRequest(expr, Approximate, overrideDeg, SyncHistory: true);
        var targetDevice = Device;

        await RunOperation(L.RunCalc, async (_, ct) =>
        {
            IsEvaluating = true;
            try
            {
                var res = await backend.EvaluateRemoteCalcAsync(targetDevice, req, ct).ConfigureAwait(true);
                string ts = DateTime.Now.ToString("HH:mm:ss");
                if (res.Success)
                {
                    string meta = $"{res.ElapsedMs} ms · {(res.IsApproximate ? L.ApproxMode : L.T("精确", "Exact"))} · status {res.CalcStatus}";
                    History.Insert(0, new RemoteCalcHistoryItem(
                        ts, expr, res.Output, res.Alternate, !string.IsNullOrWhiteSpace(res.Alternate), meta, IsError: res.CalcStatus != 0));
                    _log.Info("Calc", $"{expr} = {res.Output} ({res.ElapsedMs} ms)");
                }
                else
                {
                    string err = res.ErrorMessage ?? L.T("计算失败", "Evaluation failed");
                    History.Insert(0, new RemoteCalcHistoryItem(
                        ts, expr, err, string.Empty, false, L.T("错误", "Error"), IsError: true));
                    _log.Error("Calc", $"{expr}: {err}");
                }
            }
            finally
            {
                IsEvaluating = false;
            }
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task AbortAsync()
    {
        if (!CanAbort || Device is null) return;
        var backend = _deviceManager.GetBackend(Device);
        if (backend is null) return;

        // Deliberately bypass RunOperation so abort is not blocked behind the evaluating exclusive gate.
        try
        {
            var res = await backend.AbortRemoteCalcAsync(Device).ConfigureAwait(true);
            if (res.Success) _log.Warn("Calc", res.Message);
            else _log.Error("Calc", res.Message);
        }
        catch (Exception ex)
        {
            _log.Error("Calc", $"Abort failed: {ex.Message}");
        }
    }

    [RelayCommand]
    private void ClearHistory() => History.Clear();
}
