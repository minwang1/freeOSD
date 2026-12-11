using System;
using System.Threading.Tasks;
using MonitorControl.Core.Abstractions;

namespace MonitorControl.App.ViewModels;

public sealed partial class ControlViewModel
{
    private bool _loginStartupLoadCompleted;
    private bool _loginStartupToggling;
    private AsyncCommand? _toggleLoginStartupCommand;
    private Task? _loginStartupLoadTask;

    /// <summary>Test seam: completion of the constructor's fire-and-forget login-startup load.</summary>
    internal Task LoginStartupLoadForTests => _loginStartupLoadTask ?? Task.CompletedTask;

    /// <summary>
    /// Whether the login-startup switch may be used: the platform supports it, the initial read has
    /// completed, and no toggle is in flight. Gating on the completed load closes the race where a
    /// toggle during the constructor load was overwritten by the load's adoption.
    /// </summary>
    public bool CanToggleLoginStartup =>
        _loginStartupService?.IsSupported == true && _loginStartupLoadCompleted && !_loginStartupToggling;

    /// <summary>Flips the sign-in startup entry through the service, adopting only on success.</summary>
    public AsyncCommand ToggleLoginStartupCommand =>
        _toggleLoginStartupCommand ??= new AsyncCommand(ToggleLoginStartupAsync, () => CanToggleLoginStartup);

    private async Task LoadLoginStartupAsync()
    {
        try
        {
            if (_loginStartupService is null || !_loginStartupService.IsSupported)
            {
                _loginStartupStatus = "此平台暂不支持登录启动。";
                return;
            }

            try
            {
                _loginStartupEnabled = await _loginStartupService.GetEnabledAsync();
                _loginStartupStatus = "仅为当前 Windows 用户设置，无需管理员权限。";
            }
            catch (Exception exception)
            {
                _loginStartupStatus = $"读取登录启动状态失败：{exception.Message}";
            }
        }
        finally
        {
            _loginStartupLoadCompleted = true;
            RefreshSettingsPageState();
        }
    }

    private async Task ToggleLoginStartupAsync()
    {
        if (!CanToggleLoginStartup || _loginStartupService is null) return;

        var requested = !_loginStartupEnabled;
        _loginStartupToggling = true;
        RefreshSettingsPageState();
        try
        {
            await _loginStartupService.SetEnabledAsync(requested);
            _loginStartupEnabled = requested;
            _loginStartupStatus = requested ? "已启用登录时启动。" : "已关闭登录时启动。";
        }
        catch (Exception exception)
        {
            // The adopted value never changed, so the one-way switch re-reads the truth on refresh
            // and the rollback needs no special casing.
            _loginStartupStatus = $"更新登录启动设置失败：{exception.Message}";
        }
        finally
        {
            _loginStartupToggling = false;
            RefreshSettingsPageState();
        }
    }
}
