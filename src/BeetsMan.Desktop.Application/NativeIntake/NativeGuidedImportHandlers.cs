using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.MediaJobs;
using BeetsMan.Desktop.Application.MetadataProviders;
using BeetsMan.Desktop.Application.NativeManagement;
using BeetsMan.Host.Contracts.V1;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BeetsMan.Desktop.Application.NativeIntake;

/// <summary>Coordinates the selected desktop's scoped native guided import and retag actions.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag and FR-MEDIAWORKFLOW-001#ac-explicit-provider retain exact approval and independent file and catalog results.</remarks>
public sealed partial class NativeGuidedImportHandlers(INativeManagementOwnerResolver owner, INativeManagementReviewStore store,
    INativeLibraryWorker worker, IMetadataLookup metadata, NativeImportFiles files, INativeLibraryBindingStore entityKeys,
    Func<PrepareMediaJobImport, CommandContext, CancellationToken, Task<Outcome<MediaImportDraft>>> prepareMedia,
    INativeImportSourcePicker? picker = null, Func<RequestContext, LibraryBatchHandlers?>? batches = null, ILogger? logger = null,
    INativeImportDefaultStore? defaults = null, Guid? metadataListener = null) :
    ICommandHandler<SelectNativeImportSources, NativeImportSourceSelection>,
    ICommandHandler<BeginNativeImport, NativeImportReview>, ICommandHandler<ReviseNativeImport, NativeImportReview>,
    ICommandHandler<ApplyNativeImport, NativeImportReceipt>, IQueryHandler<GetNativeImport, NativeImportSnapshot>,
    ICommandHandler<ReviewFailedNativeImport, NativeImportReview>, INativeImportBatchRunner
{
    private readonly ILogger log = logger ?? NullLogger.Instance;

    /// <summary>Registers the typed guided native import commands and query in the application dispatcher.</summary>
    public void Register(RequestDispatcher.Builder builder) => builder
        .RegisterCommand<SelectNativeImportSources, NativeImportSourceSelection>(this)
        .RegisterCommand<BeginNativeImport, NativeImportReview>(this)
        .RegisterCommand<ReviseNativeImport, NativeImportReview>(this)
        .RegisterCommand<ApplyNativeImport, NativeImportReceipt>(this)
        .RegisterQuery<GetNativeImport, NativeImportSnapshot>(this)
        .RegisterCommand<ReviewFailedNativeImport, NativeImportReview>(this);

    /// <inheritdoc />
    public async Task<Outcome<NativeImportSourceSelection>> HandleAsync(SelectNativeImportSources command, CommandContext context,
        CancellationToken token)
    {
        if (command.IntakeOwnerId == Guid.Empty || context.OperationId == Guid.Empty || !Enum.IsDefined(command.Picker))
            return Invalid<NativeImportSourceSelection>("native-import-intake-owner-required");
        var resolved = await owner.ResolveAsync(context.Request, writable: true, token).ConfigureAwait(false);
        if (resolved is not Outcome<NativeManagementCatalogOwner>.Success { Value: var catalog })
            return Failure<NativeManagementCatalogOwner, NativeImportSourceSelection>(resolved);
        var key = Key(catalog, NativeManagementWorkflow.ImportSelection, context.OperationId);
        var previous = await store.ReadAsync(key, token).ConfigureAwait(false);
        if (previous is not Outcome<NativeManagementReviewEntry?>.Success { Value: var existing })
            return Failure<NativeManagementReviewEntry?, NativeImportSourceSelection>(previous);
        if (existing is not null)
        {
            var selection = ReadSelection(existing);
            return selection.IntakeOwnerId == command.IntakeOwnerId && ScopeMatches(existing, catalog)
                ? Success(Describe(key.ReviewId, selection)) : Conflict<NativeImportSourceSelection>("native-import-selection-owner-changed");
        }
        ImmutableArray<string> paths;
        if (!command.DroppedPaths.IsDefault)
            paths = command.DroppedPaths;
        else if (picker is not null)
            paths = await picker.PickAsync(command.IntakeOwnerId, command.Picker, token).ConfigureAwait(false);
        else
            return Invalid<NativeImportSourceSelection>("native-import-picker-unavailable");
        if (paths.IsDefaultOrEmpty)
            return new Outcome<NativeImportSourceSelection>.Cancelled();

        var unique = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var selected = ImmutableArray.CreateBuilder<NativeImportRoot>();
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(path) || !NativeImportFiles.CanSelect(path))
                return Invalid<NativeImportSourceSelection>("native-import-selection-unsupported");
            var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (unique.Add(fullPath))
                selected.Add(new(new(Guid.NewGuid(), selected.Count, Path.GetFileName(fullPath)), fullPath, null));
        }
        var payload = new NativeStoredSelection(command.IntakeOwnerId, selected.ToImmutable());
        var entry = Entry(catalog, key, NativeManagementReviewState.Draft,
            JsonSerializer.SerializeToUtf8Bytes(payload, NativeIntakeJson.Default.NativeStoredSelection));
        var saved = await store.SaveAsync(entry, 0, token).ConfigureAwait(false);
        return saved is Outcome<NativeManagementReviewEntry>.Success ? Success(Describe(key.ReviewId, payload)) :
            Failure<NativeManagementReviewEntry, NativeImportSourceSelection>(saved);
    }

    /// <inheritdoc />
    public async Task<Outcome<NativeImportReview>> HandleAsync(BeginNativeImport command, CommandContext context, CancellationToken token)
    {
        if (command.IntakeOwnerId == Guid.Empty || context.OperationId == Guid.Empty || command.Source is null)
            return Invalid<NativeImportReview>("native-import-intake-owner-required");
        var resolved = await owner.ResolveAsync(context.Request, writable: true, token).ConfigureAwait(false);
        if (resolved is not Outcome<NativeManagementCatalogOwner>.Success { Value: var catalog })
            return Failure<NativeManagementCatalogOwner, NativeImportReview>(resolved);
        var key = Key(catalog, NativeManagementWorkflow.Import, context.OperationId);
        var prior = await store.ReadAsync(key, token).ConfigureAwait(false);
        if (prior is not Outcome<NativeManagementReviewEntry?>.Success { Value: var existing })
            return Failure<NativeManagementReviewEntry?, NativeImportReview>(prior);
        if (existing is not null)
        {
            var previous = ReadImport(existing);
            return ScopeMatches(existing, catalog) && previous.Owner.IntakeOwnerId == command.IntakeOwnerId &&
                SameInput(previous.Input, command.Source) ? Success(previous.Review) :
                Conflict<NativeImportReview>("native-import-review-owner-changed");
        }

        var roots = await InputsAsync(command, context, catalog, token).ConfigureAwait(false);
        if (roots is not Outcome<ImmutableArray<NativeImportRoot>>.Success { Value: var selected })
            return Failure<ImmutableArray<NativeImportRoot>, NativeImportReview>(roots);
        var scope = new NativeImportOwner(catalog.Binding, command.IntakeOwnerId, catalog.OriginInstanceId, catalog.AgreementId);
        var initial = await InitialModeAsync(catalog.Binding, context.Request, token).ConfigureAwait(false);
        if (initial is not Outcome<NativeGuidedImportMode>.Success { Value: var mode })
            return Failure<NativeGuidedImportMode, NativeImportReview>(initial);
        var attempts = ImmutableArray.CreateBuilder<NativeImportPreparedSource>();
        foreach (var root in selected)
            await InspectSelectedRootAsync(scope, root, mode, attempts, token).ConfigureAwait(false);
        var built = WithReview(new NativeStoredImport(scope, command.Source, new(context.OperationId, 1, [], null),
            attempts.ToImmutable(), null, [], []));
        return await SaveCurrentReviewAsync(catalog, key, built, token).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<Outcome<NativeImportReview>> HandleAsync(ReviseNativeImport command, CommandContext context, CancellationToken token)
    {
        var found = await LoadAsync(command.ReviewId, context.Request, writable: true, token).ConfigureAwait(false);
        if (found is not Outcome<NativeLoadedImport>.Success { Value: var current })
            return Failure<NativeLoadedImport, NativeImportReview>(found);
        if (current.Entry.State != NativeManagementReviewState.Draft || current.Payload.Review.Revision != command.ExpectedRevision)
            return Conflict<NativeImportReview>("native-import-review-stale", current.Payload.Review.Revision);
        if (command.Decisions.IsDefault || command.Decisions.Any(decision => decision is null ||
                !Enum.IsDefined(decision.Mode) || !Enum.IsDefined(decision.Choice) || !Enum.IsDefined(decision.Collision)) ||
            command.Decisions.Select(decision => decision.SourceId).Distinct().Count() != command.Decisions.Length)
            return Invalid<NativeImportReview>("native-import-decisions-invalid");
        var pointer = await ReadCurrentAsync(current.Owner, current.Payload.Owner.IntakeOwnerId, token).ConfigureAwait(false);
        if (pointer is not Outcome<NativeManagementReviewEntry?>.Success { Value: var currentPointer })
            return Failure<NativeManagementReviewEntry?, NativeImportReview>(pointer);
        var isCurrent = NamesReview(currentPointer, command.ReviewId);
        if (!isCurrent && (command.Recovery is null || context.OperationId == Guid.Empty || context.OperationId == command.ReviewId))
            return Conflict<NativeImportReview>("native-import-review-superseded", current.Payload.Review.Revision);
        var decisions = command.Decisions.ToDictionary(decision => decision.SourceId);
        var sourceIds = current.Payload.Active.Select(source => source.Root.Descriptor.Id).ToHashSet();
        if (decisions.Keys.Any(id => !sourceIds.Contains(id)) ||
            command.Recovery is { } recovery && (!sourceIds.Contains(recovery.SourceId) || !Enum.IsDefined(recovery.Choice)))
            return Invalid<NativeImportReview>("native-import-decision-source-unknown");

        var next = ImmutableArray.CreateBuilder<NativeImportPreparedSource>(current.Payload.Active.Length);
        foreach (var source in current.Payload.Active)
        {
            var decision = decisions.GetValueOrDefault(source.Root.Descriptor.Id, source.Intent.Decision);
            if (command.Recovery is { } alternative && alternative.SourceId == source.Root.Descriptor.Id)
            {
                if (source.Lookup is null || !source.Lookup.Alternatives.Contains(alternative.Choice) ||
                    alternative.Choice == MetadataRecoveryAction.ManualTags)
                    return Invalid<NativeImportReview>("native-import-provider-recovery-unavailable");
                var provider = alternative.Choice == MetadataRecoveryAction.EmbeddedTags
                    ? MetadataProviderPreferences.EmbeddedTags : MetadataProviderPreferences.MusicBrainz;
                next.Add(await InspectAsync(current.Payload.Owner, source.Root, decision, provider, token).ConfigureAwait(false));
            }
            else if (decision.Choice == ImportChoiceKind.UseMatch && source.Lookup is null && source.Members.Length > 0)
                next.Add(await InspectAsync(current.Payload.Owner, source.Root, decision, null, token).ConfigureAwait(false));
            else if (decisions.ContainsKey(source.Root.Descriptor.Id))
                next.Add(await PlanAsync(current.Payload.Owner, source, decision, token).ConfigureAwait(false));
            else next.Add(source);
        }
        var payload = WithReview(current.Payload with
        {
            Active = next.MoveToImmutable(),
            Review = current.Payload.Review with { Id = isCurrent ? current.Payload.Review.Id : context.OperationId,
                Revision = current.Payload.Review.Revision + 1 }
        });
        return isCurrent ? await SaveReviewAsync(current, payload, currentPointer!, token).ConfigureAwait(false) :
            await SaveCurrentReviewAsync(current.Owner, Key(current.Owner, NativeManagementWorkflow.Import, payload.Review.Id), payload, token,
                currentPointer).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<Outcome<NativeImportSnapshot>> HandleAsync(GetNativeImport query, RequestContext context, CancellationToken token)
    {
        var found = await LoadAsync(query.ReviewId, context, writable: false, token).ConfigureAwait(false);
        return found is Outcome<NativeLoadedImport>.Success { Value.Payload: var payload }
            ? Success(new NativeImportSnapshot(payload.Review, payload.Receipt)) :
            Failure<NativeLoadedImport, NativeImportSnapshot>(found);
    }

    /// <inheritdoc />
    public async Task<Outcome<NativeImportReview>> HandleAsync(ReviewFailedNativeImport command, CommandContext context,
        CancellationToken token)
    {
        var found = await LoadAsync(command.ReviewId, context.Request, writable: true, token).ConfigureAwait(false);
        if (found is not Outcome<NativeLoadedImport>.Success { Value: var current })
            return Failure<NativeLoadedImport, NativeImportReview>(found);
        var previous = current.Payload;
        if (current.Entry.State != NativeManagementReviewState.Completed || previous.Review.Revision != command.ExpectedRevision ||
            previous.Receipt is not { } receipt)
            return Conflict<NativeImportReview>("native-import-retry-review-stale", previous.Review.Revision);
        if (command.FailedSourceIds.IsDefaultOrEmpty || command.FailedSourceIds.Distinct().Count() != command.FailedSourceIds.Length)
            return Invalid<NativeImportReview>("native-import-retry-sources-invalid");
        var failed = command.FailedSourceIds.ToHashSet();
        if (failed.Any(id => !previous.Active.Any(source => source.Root.Descriptor.Id == id) ||
            !receipt.Sources.Any(result => result.Source.Id == id && result.Disposition == NativeImportDisposition.Failed)))
            return Invalid<NativeImportReview>("native-import-retry-source-not-failed");
        if (context.OperationId == Guid.Empty || context.OperationId == receipt.OperationId)
            return Invalid<NativeImportReview>("native-import-operation-required");
        var active = ImmutableArray.CreateBuilder<NativeImportPreparedSource>(failed.Count);
        foreach (var prior in previous.Active.Where(source => failed.Contains(source.Root.Descriptor.Id)))
            active.Add(await InspectAsync(previous.Owner, prior.Root,
                prior.Intent.Decision with { Choice = ImportChoiceKind.Unspecified, Candidate = null }, null, token).ConfigureAwait(false));
        var history = previous.History.Add(receipt);
        var next = WithReview(previous with
        {
            Active = active.MoveToImmutable(),
            Carried = [.. receipt.Sources.Where(source => !failed.Contains(source.Source.Id))],
            History = history,
            Review = previous.Review with { Id = context.OperationId, Revision = previous.Review.Revision + 1 },
            Receipt = null
        });
        return await SaveCurrentReviewAsync(current.Owner, Key(current.Owner, NativeManagementWorkflow.Import, context.OperationId), next, token)
            .ConfigureAwait(false);
    }

    private async Task<Outcome<ImmutableArray<NativeImportRoot>>> InputsAsync(BeginNativeImport command, CommandContext context,
        NativeManagementCatalogOwner catalog, CancellationToken token)
    {
        if (command.Source is NativeImportInput.Mixed mixed && !mixed.Tracks.IsDefaultOrEmpty)
        {
            var paths = await InputsAsync(command with { Source = new NativeImportInput.Picked(mixed.SourceSelectionToken) },
                context, catalog, token).ConfigureAwait(false);
            if (paths is not Outcome<ImmutableArray<NativeImportRoot>>.Success { Value: var selected }) return paths;
            var tracks = await InputsAsync(command with { Source = new NativeImportInput.ExistingTracks(
                [.. mixed.Tracks.Select(track => track.Track)]) }, context, catalog, token).ConfigureAwait(false);
            if (tracks is not Outcome<ImmutableArray<NativeImportRoot>>.Success { Value: var retags }) return tracks;
            var count = selected.Length + retags.Length;
            if (mixed.Tracks.Any(track => track.Ordinal < 0 || track.Ordinal >= count) ||
                mixed.Tracks.Select(track => track.Ordinal).Distinct().Count() != mixed.Tracks.Length)
                return Invalid<ImmutableArray<NativeImportRoot>>("native-import-mixed-order-invalid");
            var ordered = new NativeImportRoot[count];
            for (var index = 0; index < retags.Length; index++) ordered[mixed.Tracks[index].Ordinal] = retags[index];
            var next = 0;
            for (var index = 0; index < ordered.Length; index++)
            {
                var root = ordered[index] ?? selected[next++];
                ordered[index] = root with { Descriptor = root.Descriptor with { Ordinal = index } };
            }
            return Success<ImmutableArray<NativeImportRoot>>([.. ordered]);
        }

        if (command.Source is NativeImportInput.Picked picked && picked.SourceSelectionToken != Guid.Empty)
        {
            var read = await store.ReadAsync(Key(catalog, NativeManagementWorkflow.ImportSelection, picked.SourceSelectionToken), token)
                .ConfigureAwait(false);
            if (read is not Outcome<NativeManagementReviewEntry?>.Success { Value: var result })
                return Failure<NativeManagementReviewEntry?, ImmutableArray<NativeImportRoot>>(read);
            if (result is null || !ScopeMatches(result, catalog))
                return Conflict<ImmutableArray<NativeImportRoot>>("native-import-selection-owner-changed");
            var selected = ReadSelection(result);
            return selected.IntakeOwnerId == command.IntakeOwnerId ? Success(selected.Roots) :
                Conflict<ImmutableArray<NativeImportRoot>>("native-import-selection-owner-changed");
        }
        if (command.Source is NativeImportInput.PublishedMedia publication)
        {
            var prepared = await VerifyProducerAsync(new(publication.JobId, publication.JobRevision, publication.Members),
                context, catalog.Binding, token).ConfigureAwait(false);
            if (prepared is not Outcome<ImmutableArray<MediaPublishedFile>>.Success { Value: var observed })
                return Failure<ImmutableArray<MediaPublishedFile>, ImmutableArray<NativeImportRoot>>(prepared);
            return Success<ImmutableArray<NativeImportRoot>>([.. observed.Select((file, index) =>
                new NativeImportRoot(new(Guid.NewGuid(), index, Path.GetFileName(file.Path)), file.Path, null))]);
        }
        if (command.Source is NativeImportInput.ExistingTracks existing && !existing.Tracks.IsDefaultOrEmpty &&
            existing.Tracks.Select(track => track.StableTrackId).Distinct().Count() == existing.Tracks.Length)
        {
            var records = await InspectCatalogAsync(catalog.Binding, token).ConfigureAwait(false);
            if (records is not Outcome<NativeCatalogInspection>.Success { Value: var inspection })
                return Failure<NativeCatalogInspection, ImmutableArray<NativeImportRoot>>(records);
            var roots = ImmutableArray.CreateBuilder<NativeImportRoot>(existing.Tracks.Length);
            foreach (var target in existing.Tracks)
            {
                var key = await entityKeys.ReadNativeEntityKeyAsync(catalog.Binding.LibraryId, catalog.Binding.LocalCatalogId,
                    NativeEntityKind.Item, target.StableTrackId, token).ConfigureAwait(false);
                if (key is not Outcome<NativeEntityKey?>.Success { Value: { } mapping } ||
                    mapping.LastObservedRevision != target.ExpectedRevision ||
                    inspection.Items.FirstOrDefault(item => item.NativeKey == mapping.NativeKey &&
                        item.IdentityDigest == mapping.NativeIdentityDigest) is not { RelativeAudioPath: { } relative } actual)
                    return Conflict<ImmutableArray<NativeImportRoot>>("native-import-retag-item-changed");
                var path = NativeImportFiles.RootedPath(catalog.Binding.MusicRoot, relative);
                roots.Add(new(new(Guid.NewGuid(), roots.Count, Path.GetFileName(path)), path, target, actual));
            }
            return Success(roots.MoveToImmutable());
        }
        return Invalid<ImmutableArray<NativeImportRoot>>("native-import-source-required");
    }

    private async Task<Outcome<ImmutableArray<MediaPublishedFile>>> VerifyProducerAsync(NativeImportProducerIntent origin,
        CommandContext context, NativeLibraryBinding binding, CancellationToken token)
    {
        if (origin.JobId == Guid.Empty || origin.JobRevision <= 0 || origin.Members.IsDefaultOrEmpty ||
            origin.Members.Select(member => member.PublishedOrdinal).Distinct().Count() != origin.Members.Length)
            return Invalid<ImmutableArray<MediaPublishedFile>>("native-import-producer-members-invalid");
        var prepared = await prepareMedia(new(origin.JobId, origin.JobRevision), context, token).ConfigureAwait(false);
        if (prepared is not Outcome<MediaImportDraft>.Success { Value: var published })
            return Failure<MediaImportDraft, ImmutableArray<MediaPublishedFile>>(prepared);
        if (published.JobId != origin.JobId || published.JobRevision != origin.JobRevision ||
            published.Target.LibraryId != binding.LibraryId || published.Target.LocalCatalogId != binding.LocalCatalogId)
            return Conflict<ImmutableArray<MediaPublishedFile>>("native-import-producer-scope-changed");
        if (origin.Members.Any(member => member.PublishedOrdinal < 0 || member.PublishedOrdinal >= published.Files.Length ||
                member.Sha256 != published.Files[member.PublishedOrdinal].Sha256))
            return Conflict<ImmutableArray<MediaPublishedFile>>("native-import-producer-members-changed");
        return Success<ImmutableArray<MediaPublishedFile>>([.. origin.Members.Select(member => published.Files[member.PublishedOrdinal])]);
    }

    private async Task<Outcome<NativeGuidedImportMode>> InitialModeAsync(NativeLibraryBinding binding, RequestContext context,
        CancellationToken token)
    {
        var observed = await InspectCatalogAsync(binding, token).ConfigureAwait(false);
        if (observed is not Outcome<NativeCatalogInspection>.Success { Value: var inspection })
            return Failure<NativeCatalogInspection, NativeGuidedImportMode>(observed);
        var inherited = inspection.Options.ImportMode switch
        {
            "copy" => NativeImportFileOperation.Copy,
            "inplace" => NativeImportFileOperation.InPlace,
            _ => (NativeImportFileOperation?)null
        };
        var effective = inherited;
        if (inherited.HasValue && defaults is not null && context.DirectCatalog is null)
        {
            var local = await defaults.ReadNativeImportDefaultAsync(binding, token).ConfigureAwait(false);
            if (local is not Outcome<StoredNativeImportDefault>.Success { Value: var stored })
                return Failure<StoredNativeImportDefault, NativeGuidedImportMode>(local);
            effective = stored.Override ?? inherited;
        }
        return Success(effective == NativeImportFileOperation.InPlace ? NativeGuidedImportMode.InPlace : NativeGuidedImportMode.Copy);
    }

    private async Task<Outcome<NativeCatalogInspection>> InspectCatalogAsync(NativeLibraryBinding binding, CancellationToken token)
    {
        var reply = await worker.ExecuteAsync(new(NativeWorkerOperation.Inspect, Locations(binding)), token).ConfigureAwait(false);
        return reply is { Status: NativeWorkerStatus.Success, Inspection: { } inspection } &&
            inspection.Capabilities.CapabilityDigest == binding.CapabilityDigest ? Success(inspection) :
            WorkerFailure<NativeCatalogInspection>(reply, "native-import-catalog-unavailable");
    }

    private async Task<Outcome<NativeLoadedImport>> LoadAsync(Guid id, RequestContext context, bool writable, CancellationToken token)
    {
        if (id == Guid.Empty) return Invalid<NativeLoadedImport>("native-import-review-required");
        var resolved = await owner.ResolveAsync(context, writable, token).ConfigureAwait(false);
        if (resolved is not Outcome<NativeManagementCatalogOwner>.Success { Value: var catalog })
            return Failure<NativeManagementCatalogOwner, NativeLoadedImport>(resolved);
        var stored = await store.ReadAsync(Key(catalog, NativeManagementWorkflow.Import, id), token).ConfigureAwait(false);
        if (stored is not Outcome<NativeManagementReviewEntry?>.Success { Value: var result })
            return Failure<NativeManagementReviewEntry?, NativeLoadedImport>(stored);
        if (result is null || !ScopeMatches(result, catalog))
            return Conflict<NativeLoadedImport>("native-import-review-owner-changed");
        var payload = ReadImport(result);
        if (payload.Owner.Binding != catalog.Binding || payload.Owner.OriginInstanceId != catalog.OriginInstanceId ||
            payload.Owner.AgreementId != catalog.AgreementId)
            return Conflict<NativeLoadedImport>("native-import-review-owner-changed");
        return Success(new NativeLoadedImport(catalog, result, payload));
    }

    private async Task<Outcome<NativeImportReview>> SaveCurrentReviewAsync(NativeManagementCatalogOwner scope,
        NativeManagementReviewKey key, NativeStoredImport payload, CancellationToken token, NativeManagementReviewEntry? expectedPointer = null)
    {
        var pointerFound = await ReadCurrentAsync(scope, payload.Owner.IntakeOwnerId, token).ConfigureAwait(false);
        if (pointerFound is not Outcome<NativeManagementReviewEntry?>.Success { Value: var pointer })
            return Failure<NativeManagementReviewEntry?, NativeImportReview>(pointerFound);
        if (expectedPointer is not null && (pointer is null || pointer.Revision != expectedPointer.Revision))
            return Conflict<NativeImportReview>("native-import-review-superseded");
        if (pointer is not null && !ScopeMatches(pointer, scope))
            return Conflict<NativeImportReview>("native-import-review-owner-changed");
        var pointerEntry = CurrentEntry(scope, payload.Owner.IntakeOwnerId, key.ReviewId, pointer?.Revision ?? 0);
        var newReview = ImportEntry(scope, key, payload, NativeManagementReviewState.Draft, 0);
        var saved = await store.SavePairAsync(pointerEntry, pointerEntry.Revision, newReview, 0, token).ConfigureAwait(false);
        return saved is Outcome<(NativeManagementReviewEntry First, NativeManagementReviewEntry Second)>.Success ? Success(payload.Review) :
            Failure<(NativeManagementReviewEntry First, NativeManagementReviewEntry Second), NativeImportReview>(saved);
    }

    private Task<Outcome<NativeManagementReviewEntry?>> ReadCurrentAsync(NativeManagementCatalogOwner scope, Guid intakeOwner,
        CancellationToken token) => store.ReadAsync(Key(scope, NativeManagementWorkflow.ImportCurrent, intakeOwner), token);

    private static NativeManagementReviewEntry CurrentEntry(NativeManagementCatalogOwner scope, Guid intakeOwner, Guid currentReview, long revision) =>
        Entry(scope, Key(scope, NativeManagementWorkflow.ImportCurrent, intakeOwner), NativeManagementReviewState.Draft,
            JsonSerializer.SerializeToUtf8Bytes(currentReview, NativeIntakeJson.Default.Guid), revision);

    private static bool NamesReview(NativeManagementReviewEntry? pointer, Guid id) =>
        pointer is not null && JsonSerializer.Deserialize(pointer.Payload, NativeIntakeJson.Default.Guid) == id;

    private async Task<Outcome<NativeImportReview>> SaveReviewAsync(NativeLoadedImport current, NativeStoredImport payload,
        NativeManagementReviewEntry pointer, CancellationToken token)
    {
        var entry = ImportEntry(current.Owner, current.Entry.Key, payload, NativeManagementReviewState.Draft, current.Entry.Revision);
        var saved = await store.SavePairAsync(pointer, pointer.Revision, entry, entry.Revision, token).ConfigureAwait(false);
        return saved is Outcome<(NativeManagementReviewEntry First, NativeManagementReviewEntry Second)>.Success ? Success(payload.Review) :
            Failure<(NativeManagementReviewEntry First, NativeManagementReviewEntry Second), NativeImportReview>(saved);
    }

    private static NativeStoredSelection ReadSelection(NativeManagementReviewEntry entry) =>
        JsonSerializer.Deserialize(entry.Payload, NativeIntakeJson.Default.NativeStoredSelection) ??
            throw new InvalidDataException("The retained native import selection could not be decoded.");
    private static NativeStoredImport ReadImport(NativeManagementReviewEntry entry) =>
        JsonSerializer.Deserialize(entry.Payload, NativeIntakeJson.Default.NativeStoredImport) ??
            throw new InvalidDataException("The retained native import review could not be decoded.");
    private static NativeImportSourceSelection Describe(Guid id, NativeStoredSelection selection) =>
        new(id, [.. selection.Roots.Select(root => root.Descriptor)]);
    private static bool ScopeMatches(NativeManagementReviewEntry entry, NativeManagementCatalogOwner catalog) =>
        entry.Version == 1 && entry.BindingRevision == catalog.Binding.Revision && entry.SnapshotId == catalog.SnapshotId;
    private static NativeManagementReviewKey Key(NativeManagementCatalogOwner scope, NativeManagementWorkflow workflow, Guid id) =>
        new(scope.Binding.LibraryId, scope.Binding.LocalCatalogId, scope.OriginInstanceId, scope.AgreementId, workflow, id);
    private static NativeLibraryLocations Locations(NativeLibraryBinding scope) => new(scope.ConfigPath, scope.CatalogPath, scope.MusicRoot);
    private static NativeManagementReviewEntry Entry(NativeManagementCatalogOwner scope, NativeManagementReviewKey key,
        NativeManagementReviewState state, byte[] bytes, long revision = 0, Guid? operation = null, Guid? batch = null) =>
        new(key, 1, scope.SnapshotId, scope.Binding.Revision, revision, state, operation, batch, bytes, Convert.ToHexString(SHA256.HashData(bytes)));
    private static NativeManagementReviewEntry ImportEntry(NativeManagementCatalogOwner scope, NativeManagementReviewKey key,
        NativeStoredImport payload, NativeManagementReviewState state, long revision, Guid? operation = null, Guid? batch = null) =>
        Entry(scope, key, state, JsonSerializer.SerializeToUtf8Bytes(payload, NativeIntakeJson.Default.NativeStoredImport), revision, operation, batch);
    private static bool SameInput(NativeImportInput first, NativeImportInput second) => (first, second) switch
    {
        (NativeImportInput.Picked left, NativeImportInput.Picked right) => left == right,
        (NativeImportInput.PublishedMedia left, NativeImportInput.PublishedMedia right) => left.JobId == right.JobId &&
            left.JobRevision == right.JobRevision && left.Members.SequenceEqual(right.Members),
        (NativeImportInput.ExistingTracks left, NativeImportInput.ExistingTracks right) => left.Tracks.SequenceEqual(right.Tracks),
        (NativeImportInput.Mixed left, NativeImportInput.Mixed right) => left.SourceSelectionToken == right.SourceSelectionToken &&
            left.Tracks.SequenceEqual(right.Tracks),
        _ => false
    };
    private static Outcome<T> Success<T>(T value) => new Outcome<T>.Success(value);
    private static Outcome<T> Invalid<T>(string code) => new Outcome<T>.Invalid([new(code)]);
    private static Outcome<T> Conflict<T>(string code, long? revision = null) => new Outcome<T>.Conflict(code, revision);
    private static Outcome<T> WorkerFailure<T>(NativeWorkerReply reply, string code) => reply.Status switch
    {
        NativeWorkerStatus.Invalid => Invalid<T>(reply.Code ?? code),
        NativeWorkerStatus.Stale or NativeWorkerStatus.Conflict => Conflict<T>(reply.Code ?? code),
        _ => new Outcome<T>.DependencyFailure(reply.Code ?? code, reply.Status is NativeWorkerStatus.Unavailable or NativeWorkerStatus.Pending)
    };
    private static Outcome<TResult> Failure<TSource, TResult>(Outcome<TSource> result) => result switch
    {
        Outcome<TSource>.Invalid invalid => new Outcome<TResult>.Invalid(invalid.Issues),
        Outcome<TSource>.Conflict conflict => new Outcome<TResult>.Conflict(conflict.Code, conflict.ActualRevision),
        Outcome<TSource>.Cancelled => new Outcome<TResult>.Cancelled(),
        Outcome<TSource>.DependencyFailure failure => new Outcome<TResult>.DependencyFailure(failure.Code, failure.Retryable),
        _ => throw new InvalidOperationException("An import failure was expected.")
    };
}

internal sealed record NativeImportRoot(NativeImportSelectedSource Descriptor, string Path, NativeImportRetagTarget? RetagTarget,
    NativeEntityRecord? RetagBefore = null, ImmutableArray<string>? MemberNames = null, bool? AlbumContext = null);
internal sealed record NativeStoredSelection(Guid IntakeOwnerId, ImmutableArray<NativeImportRoot> Roots);
internal sealed record NativeImportPreparedSource(NativeImportRoot Root, ImmutableArray<NativeImportInspectedMember> Members,
    NativeImportSourceIntent Intent, MetadataLookupResult? Lookup, bool Ready, MetadataReleaseDetail? Release = null);
internal sealed record NativeStoredImport(NativeImportOwner Owner, NativeImportInput Input, NativeImportReview Review,
    ImmutableArray<NativeImportPreparedSource> Active, NativeImportReceipt? Receipt,
    ImmutableArray<NativeImportSourceResult> Carried, ImmutableArray<NativeImportReceipt> History,
    NativeImportExecution? Execution = null);
internal sealed record NativeLoadedImport(NativeManagementCatalogOwner Owner, NativeManagementReviewEntry Entry, NativeStoredImport Payload);
internal sealed record NativeImportApprovalProof(NativeImportOwner Owner, Guid ReviewId, long Revision, Guid ApprovalId,
    ImmutableArray<NativeImportSourceIntent> Sources, NativeImportProducerIntent? Producer);

[JsonSerializable(typeof(Guid))]
[JsonSerializable(typeof(NativeStoredSelection))]
[JsonSerializable(typeof(NativeStoredImport))]
[JsonSerializable(typeof(NativeImportApprovalProof))]
internal sealed partial class NativeIntakeJson : JsonSerializerContext;
