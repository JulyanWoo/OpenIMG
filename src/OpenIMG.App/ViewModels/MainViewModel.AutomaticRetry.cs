using CommunityToolkit.Mvvm.Input;
using OpenIMG.Infrastructure.Configuration;

namespace OpenIMG.App.ViewModels;

public partial class MainViewModel
{
    public bool AutomaticRetryEnabled => _options.AutomaticRetryEnabled;
    public string AutomaticRetryLabel => AutomaticRetryEnabled
        ? "Reintento automático: activado" : "Reintento automático";

    [RelayCommand]
    private async Task ToggleAutomaticRetryAsync()
    {
        var previous = _options.AutomaticRetryEnabled;
        try
        {
            _options.AutomaticRetryEnabled = !previous;
            SettingsService.SaveSettings(_options, string.IsNullOrWhiteSpace(_options.SettingsPath) ? null : _options.SettingsPath);
            await _queue.SetAutomaticRetryAsync(!previous);
            QuickActionMessage = !previous
                ? "Reintentos sin límite activados. Si GPT ya recibió la foto, se recupera esa operación sin reenviar el prompt."
                : "Reintento automático desactivado. Puedes continuar la cola manualmente.";
        }
        catch (Exception)
        {
            _options.AutomaticRetryEnabled = previous;
            QuickActionMessage = "No se pudo cambiar el reintento automático. Comprueba que puedas guardar los ajustes.";
        }
        finally
        {
            OnPropertyChanged(nameof(AutomaticRetryEnabled));
            OnPropertyChanged(nameof(AutomaticRetryLabel));
            NotifyAutomationControls();
        }
    }
}
