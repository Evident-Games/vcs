using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Game.Application.Catalogs;
using Game.Application.Characters;
using Game.Application.Maintenance;
using Game.Desktop.Database;
using Game.Desktop.Layout;
using Game.Desktop.Sheet;
using Game.Desktop.Themes;

namespace Game.Desktop.Shell;

public partial class MainViewModel(
    CharacterService service, ICharacterFiles files, IDatabaseMaintenance maintenance,
    IDesktopDialogs dialogs, ThemeService themes, Func<CharacterDto, CharacterEditorViewModel> createEditor,
    ILogger<MainViewModel> logger, DisplaySettingsStore? preferencesStore = null,
    IAdvantageCatalog? advantageCatalog = null, ISkillCatalog? skillCatalog = null,
    ICharacterPdfExporter? pdfExporter = null,
    UpdateService? updates = null, DatabaseEditorViewModel? database = null, Game.Desktop.Chronicle.ChronicleEventsViewModel? narrator = null) : ObservableObject
{
    private IReadOnlyList<CharacterSummary> _all = [];
    public Game.Desktop.Chronicle.ChronicleEventsViewModel? Narrator => narrator;
    public bool CanOpenNarrator => narrator is not null;
    [ObservableProperty] private bool isNarratorOpen;

    [RelayCommand]
    private Task ToggleNarratorAsync() => RunAsync(async () =>
    {
        if (narrator is null) return;
        narrator.ApplyToCharacter = async entry =>
        {
            var target = OpenEditors.FirstOrDefault(x => x.Id == entry.CharacterId);
            if (target is null) return false;
            target.ApplyNarratorEvent(entry);
            return await target.FlushAsync();
        };
        if (!IsNarratorOpen) await narrator.LoadAsync(_all);
        IsLayoutSettingsOpen = false;
        IsHelpOpen = false;
        IsDatabaseEditorOpen = false;
        IsNarratorOpen = !IsNarratorOpen;
    });

    [ObservableProperty] private CharacterEditorViewModel? editor;

    [ObservableProperty] private CharacterSummary? selectedCharacter;

    [ObservableProperty] private string searchText = "";

    [ObservableProperty] private bool isBusy;

    [ObservableProperty] private bool isLayoutSettingsOpen;

    [ObservableProperty] private bool isHelpOpen;
    [ObservableProperty] private bool isDatabaseEditorOpen;
    public DatabaseEditorViewModel? Database => database;
    public bool CanEditDatabase => database is not null;

    [ObservableProperty] private string error = "";

    [ObservableProperty] private UpdateInfo? availableUpdate;

    [ObservableProperty] private string message = "Modo provisorio: banco local criado automaticamente. Nenhuma configuracao necessaria.";

    public ObservableCollection<CharacterSummary> Characters { get; } = [];

    public ObservableCollection<CharacterEditorViewModel> OpenEditors { get; } = [];

    public bool HasOpenEditors => OpenEditors.Count != 0;

    public bool HasManyOpen => OpenEditors.Count > 1;

    public int SheetColumns => OpenEditors.Count switch { <= 2 => Math.Max(1, OpenEditors.Count), <= 4 => 2, _ => 3 };

    [ObservableProperty] private bool splitWindows;
    [ObservableProperty] private bool floatingWindows;

    partial void OnFloatingWindowsChanged(bool value) => NotifyLayout();

    partial void OnSplitWindowsChanged(bool value) => NotifyLayout();

    public bool IsSideBySide => SplitWindows && HasManyOpen;

    public int LayoutColumns => IsSideBySide ? SheetColumns : 1;

    public bool IsHome => Editor is null;

    public bool IsEditing => Editor is not null;

    public bool IsIdle => !IsBusy;

    public bool HasCharacters => Characters.Count != 0;

    public bool HasCreatedCharacters => _all.Count != 0;

    public bool IsEmpty => !HasCharacters;

    public bool HasSelection => SelectedCharacter is not null;

    public string CountLabel => $"{Characters.Count} personagem(ns)";

    public DisplaySettingsViewModel Display { get; } = new();

    public bool CanActOnCharacter => Editor is not null || SelectedCharacter is not null;

    private bool _displayInitialized;

    private Task _warmUp = Task.CompletedTask;

    partial void OnIsBusyChanged(bool value) => OnPropertyChanged(nameof(IsIdle));

    public Task InitializeAsync() => RunAsync(async () =>
    {
        await RefreshAsync();
        if (_warmUp.IsCompleted) _warmUp = WarmUpSaveAsync();
        if (!_displayInitialized)
        {
            try
            {
                preferencesStore?.Load(Display);
                if (preferencesStore is not null) themes.Apply(Display.ThemeId);
            }
            finally
            {
                Display.Changed += OnDisplayChanged;
                _displayInitialized = true;
                RefreshHudProfile();
            }
        }
        await InitializeHudAsync();
    });

    private void OnDisplayChanged(object? sender, EventArgs e)
    {
        NotifyLayout();
        RefreshHudProfile();
        try
        {
            if (preferencesStore is not null)
            {
                themes.Apply(Display.ThemeId);
                preferencesStore.Save(Display);
            }
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Falha ao aplicar preferencias de exibicao");
            Error = $"Nao foi possivel salvar as preferencias: {exception.Message}";
        }
    }

    public async Task CheckForUpdateAsync()
    {
        if (updates is null) return;
        try { AvailableUpdate = await updates.CheckAsync(); }
        catch (Exception exception)
        {
            // Offline or GitHub unreachable: the app keeps working without notice.
            logger.LogWarning(exception, "Checagem de atualizacao falhou");
            return;
        }
        if (AvailableUpdate is not null)
            Message = $"Nova versao {AvailableUpdate.Version} disponivel (atual {UpdateService.CurrentVersion}). Clique em Atualizar.";
    }

    [RelayCommand]
    private async Task UpdateAsync()
    {
        var restart = false;
        await RunAsync(async () =>
        {
            if (updates is null || AvailableUpdate is not { } update) return;
            await _warmUp;
            if (!await CloseAllEditorsAsync()) return;
            Message = "Baixando atualizacao...";
            restart = await updates.ApplyAsync(update);
            if (!restart)
            {
                UpdateService.OpenPage(update.PageUrl);
                Message = "Sem permissao para atualizar aqui. Baixe a nova versao na pagina aberta.";
            }
        });
        if (restart) System.Windows.Application.Current.Shutdown();
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (IsBusy)
        {
            Error = "Aguarde a operacao atual antes de iniciar outra.";
            return;
        }
        IsBusy = true;
        Error = "";
        try { await action(); }
        catch (Exception exception)
        {
            logger.LogError(exception, "Falha na operacao desktop");
            Error = exception.Message;
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private void ToggleLayoutSettings()
    {
        IsNarratorOpen = false;
        IsHelpOpen = false;
        IsDatabaseEditorOpen = false;
        if (!IsLayoutSettingsOpen) Display.IsEditingNpc = Editor?.IsNpc ?? false;
        IsLayoutSettingsOpen = !IsLayoutSettingsOpen;
    }

    [RelayCommand]
    private void ToggleHelp()
    {
        IsLayoutSettingsOpen = false;
        IsDatabaseEditorOpen = false;
        IsHelpOpen = !IsHelpOpen;
    }

    [RelayCommand]
    private Task ToggleDatabaseEditorAsync() => RunAsync(async () =>
    {
        if (database is null) return;
        IsLayoutSettingsOpen = false;
        IsHelpOpen = false;
        if (!IsDatabaseEditorOpen) await database.LoadAsync();
        IsDatabaseEditorOpen = !IsDatabaseEditorOpen;
    });

    public async Task<bool> TryCloseAsync()
    {
        if (IsBusy)
        {
            Error = "Aguarde a operacao em andamento antes de fechar.";
            return false;
        }
        await _warmUp;
        return await CloseAllEditorsAsync();
    }

    /// <summary>Background warm-up so the first autosave does not stall the UI; failures only cost that speed-up.</summary>
    private async Task WarmUpSaveAsync()
    {
        try { await Task.Run(() => service.WarmUpAsync()); }
        catch (Exception exception) { logger.LogDebug(exception, "Aquecimento do salvamento falhou"); }
    }
}
