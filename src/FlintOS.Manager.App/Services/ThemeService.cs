using Avalonia;
using Avalonia.Styling;

namespace FlintOS.Manager.App.Services;

public interface IThemeService
{
    AppThemeMode Mode { get; }
    bool IsDarkEffective { get; }
    void Apply(AppThemeMode mode, bool persist = true);
    AppThemeMode CycleNext();
}

public sealed class ThemeService : IThemeService
{
    private readonly IUserSettingsService _settings;

    public AppThemeMode Mode { get; private set; } = AppThemeMode.Light;

    public bool IsDarkEffective
    {
        get
        {
            if (Mode == AppThemeMode.Dark) return true;
            if (Mode == AppThemeMode.Light) return false;
            return Application.Current?.ActualThemeVariant == ThemeVariant.Dark;
        }
    }

    public ThemeService(IUserSettingsService settings)
    {
        _settings = settings;
    }

    public void Apply(AppThemeMode mode, bool persist = true)
    {
        Mode = mode;
        if (Application.Current is not null)
        {
            Application.Current.RequestedThemeVariant = mode switch
            {
                AppThemeMode.Dark => ThemeVariant.Dark,
                AppThemeMode.System => ThemeVariant.Default,
                _ => ThemeVariant.Light,
            };
        }

        if (persist)
        {
            var prev = _settings.Load();
            _settings.Save(prev with { ThemeMode = mode });
        }
    }

    public AppThemeMode CycleNext()
    {
        AppThemeMode next = Mode switch
        {
            AppThemeMode.Light => AppThemeMode.Dark,
            AppThemeMode.Dark => AppThemeMode.System,
            _ => AppThemeMode.Light,
        };
        Apply(next);
        return next;
    }
}
