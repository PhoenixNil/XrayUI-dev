using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using XrayUI.Models;
using XrayUI.Services;
using XrayUI.ViewModels;

namespace XrayUI.Tests;

public class CustomRulesViewModelTests
{
    private readonly SettingsService _settings = new();
    private readonly ProfileTestDialogs _dialogs = new();
    private readonly XrayService _xray = new();
    private int _reapplied;

    private static JsonObject Advanced() =>
        JsonNode.Parse("""{"rules":[{"domain":["example.com"],"outboundTag":"direct"}]}""")!.AsObject();

    private async Task<CustomRulesViewModel> LoadAsync(bool isTunMode = false)
    {
        var vm = new CustomRulesViewModel(
            _settings, _xray, _dialogs, isTunMode, () => { _reapplied++; return Task.CompletedTask; });
        await vm.LoadAsync();
        return vm;
    }

    [Fact]
    public async Task SmartMode_ShowsTheBuiltInRulesOfTheRegion()
    {
        _settings.Settings.RoutingRegion = "ir";
        var vm = await LoadAsync();

        Assert.Equal("CustomRules_BuiltInTitle(Iran)", vm.BaseRulesTitle);
        Assert.Contains("geosite:category-ir", vm.BaseRules[1].Summary);
        Assert.Equal(Visibility.Collapsed, vm.RestoreVisibility);
        Assert.Equal(Visibility.Collapsed, vm.TunQuicVisibility);
        Assert.Equal(Visibility.Collapsed, vm.TunNoteVisibility);
    }

    [Fact]
    public async Task GlobalMode_IgnoresAdvancedRoutingAsTheBuilderDoes()
    {
        _settings.Settings.RoutingMode = "global";
        _settings.Settings.AdvancedRouting = Advanced();
        var vm = await LoadAsync(isTunMode: true);

        Assert.Equal("Global", vm.BaseRulesTitle);
        Assert.Equal("All traffic", Assert.Single(vm.BaseRules).Summary);
        Assert.Equal(Visibility.Collapsed, vm.RestoreVisibility);
        Assert.Equal(Visibility.Visible, vm.TunQuicVisibility);
        Assert.Equal(Visibility.Collapsed, vm.TunNoteVisibility);
        Assert.False(vm.IsDomainStrategyEnabled);
    }

    [Fact]
    public async Task DomainStrategy_OfTheBuiltInRulesIsWrittenOnlyBySave()
    {
        var vm = await LoadAsync();
        Assert.Equal("AsIs", vm.DomainStrategy);
        Assert.True(vm.IsDomainStrategyEnabled);

        vm.DomainStrategy = "IPIfNonMatch";

        Assert.Equal("AsIs", _settings.Settings.RoutingDomainStrategy);

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal("IPIfNonMatch", _settings.Settings.RoutingDomainStrategy);
        Assert.Equal("IPIfNonMatch", (await LoadAsync()).DomainStrategy);
    }

    [Fact]
    public async Task DomainStrategy_OfAdvancedRoutingIsReadFromAndWrittenToItsJson()
    {
        var advanced = Advanced();
        advanced["domainStrategy"] = "ipondemand";
        _settings.Settings.AdvancedRouting = advanced;
        var vm = await LoadAsync();
        Assert.Equal("IPOnDemand", vm.DomainStrategy);

        vm.DomainStrategy = "IPIfNonMatch";
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal("IPIfNonMatch", advanced["domainStrategy"]!.GetValue<string>());
        Assert.Equal("AsIs", _settings.Settings.RoutingDomainStrategy);
    }

    [Theory]
    [InlineData("""{"rules":[]}""", "AsIs")]
    [InlineData("""{"domainStrategy":"ipondemand","rules":[]}""", "IPOnDemand")]
    [InlineData("""{"domainStrategy":"AsIs","domainStrategy":"IPOnDemand"}""", null)]
    public async Task DomainStrategy_LeftAloneKeepsAdvancedRoutingAsWritten(string json, string? shown)
    {
        _settings.Settings.AdvancedRouting = JsonNode.Parse(json)!.AsObject();
        var vm = await LoadAsync();
        Assert.Equal(shown, vm.DomainStrategy);
        Assert.Equal(shown is not null, vm.IsDomainStrategyEnabled);

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(json, _settings.Settings.AdvancedRouting.ToJsonString());
    }

    [Fact]
    public async Task DomainStrategy_SaveSurvivesAdvancedRoutingThatJustBecameUnreadable()
    {
        const string json = """{"rules":[],"rules":[]}""";
        _settings.Settings.AdvancedRouting = Advanced();
        var vm = await LoadAsync();
        vm.DomainStrategy = "IPIfNonMatch";
        var changed = new AppSettings { AdvancedRouting = JsonNode.Parse(json)!.AsObject() };
        _settings.Load = () => Task.FromResult(changed);

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(json, changed.AdvancedRouting.ToJsonString());
    }

    [Fact]
    public async Task DomainStrategy_RestoreShowsTheBuiltInRulesOwn()
    {
        _settings.Settings.RoutingDomainStrategy = "IPIfNonMatch";
        _settings.Settings.AdvancedRouting = Advanced();
        var vm = await LoadAsync();
        Assert.Equal("AsIs", vm.DomainStrategy);

        await vm.RestoreBuiltInRulesCommand.ExecuteAsync(null);
        Assert.Equal("IPIfNonMatch", vm.DomainStrategy);

        vm.DomainStrategy = "IPOnDemand";
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal("IPOnDemand", _settings.Settings.RoutingDomainStrategy);
    }

    [Fact]
    public async Task QuicBlock_SwitchHidesTheOrderNoteAndIsWrittenOnlyBySave()
    {
        var vm = await LoadAsync(isTunMode: true);
        Assert.True(vm.IsTunQuicBlocked);
        Assert.Equal(Visibility.Visible, vm.TunNoteVisibility);

        vm.IsTunQuicBlocked = false;

        Assert.Equal(Visibility.Visible, vm.TunQuicVisibility);
        Assert.Equal(Visibility.Collapsed, vm.TunNoteVisibility);
        Assert.True(_settings.Settings.TunQuicBlockEnabled);

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.False(_settings.Settings.TunQuicBlockEnabled);
        Assert.False((await LoadAsync(isTunMode: true)).IsTunQuicBlocked);
    }

    [Theory]
    [InlineData("smart", false, 1)]
    [InlineData("global", false, 0)]
    [InlineData("global", true, 1)]
    public async Task Save_ReappliesInGlobalModeOnlyWhenTheQuicBlockChanged(
        string mode, bool switchBlock, int reapplied)
    {
        _settings.Settings.RoutingMode = mode;
        _xray.IsRunning = true;
        var vm = await LoadAsync(isTunMode: true);
        if (switchBlock) vm.IsTunQuicBlocked = false;

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(reapplied, _reapplied);
    }

    [Fact]
    public async Task Restore_ShowsTheBuiltInRulesButOnlySaveDropsAdvancedRouting()
    {
        _settings.Settings.AdvancedRouting = Advanced();
        var vm = await LoadAsync();
        Assert.Equal("Advanced", vm.BaseRulesTitle);
        Assert.Equal("example.com", vm.BaseRules[0].Summary);
        Assert.Equal(Visibility.Visible, vm.RestoreVisibility);

        await vm.RestoreBuiltInRulesCommand.ExecuteAsync(null);

        Assert.Equal("CustomRules_BuiltInTitle(China)", vm.BaseRulesTitle);
        Assert.Equal(Visibility.Collapsed, vm.RestoreVisibility);
        Assert.NotNull(_settings.Settings.AdvancedRouting);
        Assert.False(_settings.Settings.SkipInitialImport);

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Null(_settings.Settings.AdvancedRouting);
        Assert.True(_settings.Settings.SkipInitialImport);
    }

    [Fact]
    public async Task Restore_DeclinedKeepsAdvancedRoutingThroughSave()
    {
        _settings.Settings.AdvancedRouting = Advanced();
        _dialogs.Confirm = () => Task.FromResult(false);
        var vm = await LoadAsync();

        await vm.RestoreBuiltInRulesCommand.ExecuteAsync(null);
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal("Advanced", vm.BaseRulesTitle);
        Assert.NotNull(_settings.Settings.AdvancedRouting);
        Assert.False(_settings.Settings.SkipInitialImport);
    }

    private static async Task<CustomRoutingRule> EditEverythingAsync(CustomRulesViewModel vm)
    {
        var unsaved = new CustomRoutingRule { Match = "unsaved.example" };
        vm.Rules.Add(unsaved);
        vm.IsTunQuicBlocked = false;
        await vm.RestoreBuiltInRulesCommand.ExecuteAsync(null);
        vm.DomainStrategy = "IPOnDemand";
        return unsaved;
    }

    [Fact]
    public async Task Save_ThatCannotWriteKeepsTheWindowOpenUntilARetrySucceeds()
    {
        _settings.Settings.RoutingMode = "global";
        _xray.IsRunning = true;
        var vm = await LoadAsync(isTunMode: true);
        var closed = 0;
        vm.CloseRequested += (_, _) => closed++;
        vm.IsTunQuicBlocked = false;
        _settings.Save = _ => Task.FromException<bool>(new IOException("In use"));

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal("Save failed", Assert.Single(_dialogs.ErrorTitles));
        Assert.Equal((0, 0), (closed, _reapplied));
        Assert.False(vm.IsTunQuicBlocked);

        _settings.Save = _ => Task.FromResult(true);
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal((1, 1), (closed, _reapplied));
        Assert.False(_settings.Settings.TunQuicBlockEnabled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Save_ThatCannotWriteTakesTheEditsBackFromTheSharedSettings(bool restore)
    {
        _settings.Settings.AdvancedRouting = Advanced();
        _settings.Settings.CustomRules = [new() { Match = "a.example" }];
        var before = _settings.Settings.Clone();
        var vm = await LoadAsync(isTunMode: true);
        vm.Rules.Add(new CustomRoutingRule { Match = "unsaved.example" });
        vm.IsTunQuicBlocked = false;
        if (restore) await vm.RestoreBuiltInRulesCommand.ExecuteAsync(null);
        vm.DomainStrategy = "IPOnDemand";
        _settings.Save = _ => Task.FromException<bool>(new IOException("In use"));

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(
            JsonSerializer.Serialize(before, AppJsonSerializerContext.Default.AppSettings),
            JsonSerializer.Serialize(_settings.Settings, AppJsonSerializerContext.Default.AppSettings));
        Assert.Equal(2, vm.Rules.Count);
        Assert.Equal("IPOnDemand", vm.DomainStrategy);
    }

    [Fact]
    public async Task LoadAgain_KeepsUnsavedEditsWhileTheFileIsUnchanged()
    {
        _settings.Settings.AdvancedRouting = Advanced();
        var vm = await LoadAsync(isTunMode: true);
        var unsaved = await EditEverythingAsync(vm);

        await vm.LoadAsync();

        Assert.Same(unsaved, Assert.Single(vm.Rules));
        Assert.False(vm.IsTunQuicBlocked);
        Assert.Equal("IPOnDemand", vm.DomainStrategy);
        Assert.Equal("CustomRules_BuiltInTitle(China)", vm.BaseRulesTitle);
    }

    [Fact]
    public async Task LoadAgain_ReloadsAChangedFileWhenThereAreNoUnsavedEdits()
    {
        _settings.Settings.AdvancedRouting = Advanced();
        var vm = await LoadAsync(isTunMode: true);
        var changed = new AppSettings
        {
            AdvancedRouting = Advanced(),
            CustomRules = [new() { Match = "by.hand" }],
            TunQuicBlockEnabled = false,
            RoutingDomainStrategy = "IPOnDemand",
        };
        _settings.Load = () => Task.FromResult(changed);

        await vm.LoadAsync();

        Assert.False(vm.IsExternalChangePending);
        Assert.Equal("by.hand", Assert.Single(vm.Rules).Match);
        Assert.False(vm.IsTunQuicBlocked);
        Assert.Equal("Advanced", vm.BaseRulesTitle);
    }

    [Fact]
    public async Task LoadAgain_KeepsUnsavedEditsAndWarnsWhenTheFileChangedOutside()
    {
        _settings.Settings.AdvancedRouting = Advanced();
        var vm = await LoadAsync(isTunMode: true);
        var unsaved = await EditEverythingAsync(vm);
        var changed = new AppSettings { AdvancedRouting = Advanced(), CustomRules = [new() { Match = "by.hand" }] };
        _settings.Load = () => Task.FromResult(changed);

        await vm.LoadAsync();

        Assert.True(vm.IsExternalChangePending);
        Assert.Equal(Visibility.Visible, vm.ExternalChangeVisibility);
        Assert.Same(unsaved, Assert.Single(vm.Rules));
        Assert.False(vm.IsTunQuicBlocked);
        Assert.Equal("IPOnDemand", vm.DomainStrategy);
        Assert.Equal("CustomRules_BuiltInTitle(China)", vm.BaseRulesTitle);

        await vm.ReloadFromDiskCommand.ExecuteAsync(null);

        Assert.False(vm.IsExternalChangePending);
        Assert.Equal(Visibility.Collapsed, vm.ExternalChangeVisibility);
        Assert.Equal("by.hand", Assert.Single(vm.Rules).Match);
        Assert.True(vm.IsTunQuicBlocked);
        Assert.Equal("AsIs", vm.DomainStrategy);
        Assert.Equal("Advanced", vm.BaseRulesTitle);

        await vm.SaveCommand.ExecuteAsync(null);
        Assert.NotNull(changed.AdvancedRouting);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EditRule_HoldsBackAReloadUntilTheDialogCloses(bool confirmed)
    {
        _settings.Settings.CustomRules = [new() { Match = "a.example" }];
        var vm = await LoadAsync();
        var original = vm.Rules[0];
        var dialog = new TaskCompletionSource<CustomRoutingRule?>();
        vm.ShowRuleDialogAsync = _ => dialog.Task;
        var changed = new AppSettings { CustomRules = [new() { Match = "by.hand" }] };
        _settings.Load = () => Task.FromResult(changed);

        var editing = vm.EditRuleCommand.ExecuteAsync(original);
        await vm.LoadAsync();

        Assert.Same(original, Assert.Single(vm.Rules));
        Assert.True(vm.IsExternalChangePending);

        dialog.SetResult(confirmed ? new CustomRoutingRule { Match = "from.dialog" } : null);
        await editing;

        Assert.Equal(confirmed ? "from.dialog" : "by.hand", Assert.Single(vm.Rules).Match);
        Assert.Equal(confirmed, vm.IsExternalChangePending);
    }

    [Fact]
    public async Task AddRule_AppendsWhatTheDialogReturns()
    {
        _settings.Settings.CustomRules = [new() { Match = "a.example" }];
        var vm = await LoadAsync();

        vm.ShowRuleDialogAsync = _ => Task.FromResult<CustomRoutingRule?>(null);
        await vm.AddRuleCommand.ExecuteAsync(null);
        Assert.Single(vm.Rules);

        vm.ShowRuleDialogAsync = existing =>
        {
            Assert.Null(existing);
            return Task.FromResult<CustomRoutingRule?>(new() { Match = "b.example" });
        };
        await vm.AddRuleCommand.ExecuteAsync(null);
        Assert.Equal(["a.example", "b.example"], vm.Rules.Select(rule => rule.Match));
    }

    [Fact]
    public async Task LoadAgain_FollowsTheRoutingModeSwitchedInTheSharedSettings()
    {
        var vm = await LoadAsync();
        var unsaved = new CustomRoutingRule { Match = "unsaved.example" };
        vm.Rules.Add(unsaved);
        _settings.Settings.RoutingMode = "global";

        await vm.LoadAsync();

        Assert.Equal(Visibility.Visible, vm.NotEffectiveVisibility);
        Assert.Equal("Global", vm.BaseRulesTitle);
        Assert.False(vm.IsDomainStrategyEnabled);
        Assert.Same(unsaved, Assert.Single(vm.Rules));
    }

    [Fact]
    public async Task Save_PreservesUntouchedExternalEditsWhenSavingOtherChanges()
    {
        _settings.Settings.AdvancedRouting = Advanced();
        var vm = await LoadAsync(isTunMode: true);
        vm.Rules.Add(new CustomRoutingRule { Match = "ui.example" });

        var changed = new AppSettings
        {
            AdvancedRouting = JsonNode.Parse("""{"domainStrategy":"IPIfNonMatch","rules":[{"domain":["disk.example"],"outboundTag":"direct"}]}""")!.AsObject(),
            TunQuicBlockEnabled = false,
        };
        _settings.Load = () => Task.FromResult(changed);

        await vm.LoadAsync();
        Assert.True(vm.IsExternalChangePending);

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal("ui.example", Assert.Single(changed.CustomRules!).Match);
        Assert.Equal("IPIfNonMatch", changed.AdvancedRouting["domainStrategy"]!.GetValue<string>());
        Assert.False(changed.TunQuicBlockEnabled);
    }

    [Fact]
    public async Task Save_WaitsForAnInFlightActivationReloadBeforeWriting()
    {
        var vm = await LoadAsync(isTunMode: true);
        var gate = new TaskCompletionSource<AppSettings>();
        var changed = new AppSettings
        {
            CustomRules = [new() { Match = "by.hand" }],
            TunQuicBlockEnabled = false,
        };
        _settings.Load = () => gate.Task;

        var reloadTask = vm.LoadAsync();
        var saveTask = vm.SaveCommand.ExecuteAsync(null);

        gate.SetResult(changed);
        await Task.WhenAll(reloadTask, saveTask);

        Assert.Equal("by.hand", Assert.Single(changed.CustomRules!).Match);
        Assert.False(changed.TunQuicBlockEnabled);
    }

    [Fact]
    public async Task LoadAgain_KeepsTheDisplayAndWarnsWhileTheFileIsInvalid()
    {
        var vm = await LoadAsync(isTunMode: true);
        var unsaved = await EditEverythingAsync(vm);
        _settings.Load = () => Task.FromResult(new AppSettings { IsFailedLoadFallback = true });

        await vm.LoadAsync();
        await vm.LoadAsync();

        Assert.True(vm.IsFileInvalid);
        Assert.False(vm.IsExternalChangePending);
        Assert.Same(unsaved, Assert.Single(vm.Rules));

        // Repairing settings.json on disk produces a new AppSettings instance (new mtime).
        var repaired = new AppSettings();
        _settings.Load = () => Task.FromResult(repaired);
        await vm.LoadAsync();

        Assert.False(vm.IsFileInvalid);
        Assert.True(vm.IsExternalChangePending);
        Assert.Same(unsaved, Assert.Single(vm.Rules));
    }

    [Fact]
    public async Task AdvancedEditor_ShowsTheRulesItSeedsRightAway()
    {
        _settings.Settings.RoutingDomainStrategy = "IPIfNonMatch";
        var vm = await LoadAsync();

        await vm.OpenAdvancedEditorCommand.ExecuteAsync(null);

        Assert.Equal("IPIfNonMatch", _settings.Settings.AdvancedRouting!["domainStrategy"]!.GetValue<string>());
        Assert.Equal("Advanced", vm.BaseRulesTitle);
        Assert.Equal(Visibility.Visible, vm.RestoreVisibility);
    }

    [Fact]
    public async Task AdvancedEditor_ThatCannotSeedLeavesTheSharedSettingsOnTheBuiltInRules()
    {
        var vm = await LoadAsync();
        _settings.Save = _ => Task.FromException<bool>(new IOException("In use"));

        await vm.OpenAdvancedEditorCommand.ExecuteAsync(null);

        Assert.Equal("Prepare failed", Assert.Single(_dialogs.ErrorTitles));
        Assert.Null(_settings.Settings.AdvancedRouting);
        Assert.Equal("CustomRules_BuiltInTitle(China)", vm.BaseRulesTitle);
    }
}
