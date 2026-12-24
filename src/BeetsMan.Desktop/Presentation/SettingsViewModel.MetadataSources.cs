using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.MetadataProviders;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BeetsMan.Desktop.Presentation;

public sealed partial class SettingsViewModel
{
    private const string MetadataSourcesSlot = "metadata-sources";
    private const string MetadataPreferenceSlot = "metadata-source-preference";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(SavedMetadataProvider), nameof(ProposedMetadataProvider))]
    private ImmutableArray<MetadataProviderDescriptor> metadataProviderOptions = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(SavedMetadataProvider))]
    private EffectivePreference? effectiveMetadataSource;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ProposedMetadataProvider))]
    private PreferenceEdit? metadataSourceDraft;

    [ObservableProperty] private PresentationFailure? metadataSourceFailure;

    /// <summary>Gets the provider and declared capabilities for the accepted local setting.</summary>
    public MetadataProviderDescriptor? SavedMetadataProvider => FindMetadataProvider(EffectiveMetadataSource?.Value);

    /// <summary>Gets the provider and capabilities under review before applying the local setting.</summary>
    public MetadataProviderDescriptor? ProposedMetadataProvider => FindMetadataProvider(MetadataSourceDraft?.Value);

    /// <summary>Reads the configured providers and effective local source for the Settings card.</summary>
    /// <remarks>2026-12-13: Bind the approved source Settings route for FR-MEDIAWORKFLOW-001#ac-explicit-provider.</remarks>
    [RelayCommand(CanExecute = nameof(CanLoadMetadataSources))]
    private async Task LoadMetadataSourcesAsync(CancellationToken token)
    {
        var scope = Scope;
        if (!CanLoadMetadataSources() || !await ReadAsync(new GetMetadataProviders(), MetadataSourcesSlot,
            providers => MetadataProviderOptions = providers, token, providers => !providers.IsDefault).ConfigureAwait(true))
            return;
        if (Scope == scope && CanLoadMetadataSources())
            await ReadAsync(new GetPreference(MetadataProviderPreferences.Source), MetadataPreferenceSlot,
                current => EffectiveMetadataSource = current, token, AcceptsMetadataSource).ConfigureAwait(true);
    }

    private bool CanLoadMetadataSources() => CanWrite;

    /// <summary>Stages a configured provider by stable ID for explicit local review.</summary>
    [RelayCommand(CanExecute = nameof(CanStageMetadataSource))]
    private void StageMetadataSource(string? providerId)
    {
        if (!CanStageMetadataSource(providerId) || EffectiveMetadataSource is not { } accepted || providerId is null)
            return;
        var selected = new PreferenceValue.Text(providerId);
        MetadataSourceDraft = accepted.Value == selected ? null : new(accepted.Key, selected, accepted.Revision);
        ClearMetadataSourceFailure();
    }

    private bool CanStageMetadataSource(string? providerId) => CanWrite &&
        EffectiveMetadataSource is { CanEditLocal: true } && providerId is not null &&
        FindMetadataProvider(new PreferenceValue.Text(providerId)) is not null;

    /// <summary>Writes the exact draft to the local preference owner and projects its accepted readback.</summary>
    [RelayCommand(CanExecute = nameof(CanApplyMetadataSource))]
    private Task ApplyMetadataSourceAsync(CancellationToken token)
    {
        if (!CanApplyMetadataSource() || MetadataSourceDraft is not { } draft)
            return Task.CompletedTask;

        DiscardQuery(MetadataPreferenceSlot);
        ClearMetadataSourceFailure();
        var previousFailure = Failure;
        return WriteAsync(new SetLocalOverride(draft.Key, draft.Value, draft.Revision), accepted =>
        {
            EffectiveMetadataSource = accepted;
            MetadataSourceDraft = null;
        }, token, accepted => AcceptsMetadataWrite(accepted, draft), blocksInteraction: true,
            afterResult: () => RecoverMetadataSourceAsync(draft, previousFailure, token));
    }

    private bool CanApplyMetadataSource() => CanWrite && EffectiveMetadataSource is { CanEditLocal: true } &&
        MetadataSourceDraft is { Key: MetadataProviderPreferences.Source } draft && FindMetadataProvider(draft.Value) is not null;

    /// <summary>Discards the provider draft and its feedback without issuing a command.</summary>
    [RelayCommand(CanExecute = nameof(CanCancelMetadataSource))]
    private void CancelMetadataSource()
    {
        if (!CanCancelMetadataSource())
            return;
        MetadataSourceDraft = null;
        ClearMetadataSourceFailure();
    }

    private bool CanCancelMetadataSource() => CanWrite && MetadataSourceDraft is not null;

    private Task RecoverMetadataSourceAsync(PreferenceEdit draft, PresentationFailure? previousFailure, CancellationToken token)
    {
        if (MetadataSourceDraft != draft || Failure is not { } failure || failure == previousFailure ||
            failure.RequestType != typeof(SetLocalOverride))
            return Task.CompletedTask;
        MetadataSourceFailure = failure;
        if (failure is not { Kind: PresentationFailureKind.Conflict, Code: "stale-local-preferences" })
            return Task.CompletedTask;

        return ReadAsync(new GetPreference(MetadataProviderPreferences.Source), MetadataPreferenceSlot, current =>
        {
            EffectiveMetadataSource = current;
            MetadataSourceDraft = draft with { Revision = current.Revision };
        }, token, current => MetadataSourceDraft == draft && AcceptsMetadataSource(current) && current.Revision > draft.Revision &&
            (failure.ActualRevision is null || current.Revision >= failure.ActualRevision.Value), preserveFailure: true);
    }

    private bool AcceptsMetadataSource(EffectivePreference value) =>
        string.Equals(value.Key, MetadataProviderPreferences.Source, StringComparison.Ordinal) &&
        value is { CanEditShared: false, SharedDefault: null, Value: PreferenceValue.Text source,
            Source: PreferenceSource.BuiltIn or PreferenceSource.LocalOverride } &&
        MetadataProviderPreferences.IsProviderId(source.Value) && value.Revision >= (EffectiveMetadataSource?.Revision ?? 0);

    private bool AcceptsMetadataWrite(EffectivePreference accepted, PreferenceEdit draft) =>
        MetadataSourceDraft == draft && AcceptsMetadataSource(accepted) && accepted.Source == PreferenceSource.LocalOverride &&
        accepted.Value == draft.Value && (accepted.Revision > draft.Revision ||
            EffectiveMetadataSource is { Source: PreferenceSource.LocalOverride } current && current.Revision == accepted.Revision && current.Value == draft.Value);

    private MetadataProviderDescriptor? FindMetadataProvider(PreferenceValue? preference) =>
        preference is PreferenceValue.Text id && !MetadataProviderOptions.IsDefault
            ? MetadataProviderOptions.FirstOrDefault(provider => string.Equals(provider.Id, id.Value, StringComparison.Ordinal)) : null;

    private void ClearMetadataSourceFailure()
    {
        if (MetadataSourceFailure is { } feedback && Failure == feedback)
            ClearFailure();
        MetadataSourceFailure = null;
    }

    private void NotifyMetadataSourceCommands()
    {
        LoadMetadataSourcesCommand.NotifyCanExecuteChanged();
        StageMetadataSourceCommand.NotifyCanExecuteChanged();
        ApplyMetadataSourceCommand.NotifyCanExecuteChanged();
        CancelMetadataSourceCommand.NotifyCanExecuteChanged();
    }

    partial void OnMetadataProviderOptionsChanged(ImmutableArray<MetadataProviderDescriptor> value) => NotifyMetadataSourceCommands();
    partial void OnEffectiveMetadataSourceChanged(EffectivePreference? value) => NotifyMetadataSourceCommands();
    partial void OnMetadataSourceDraftChanged(PreferenceEdit? value) => NotifyMetadataSourceCommands();
}
