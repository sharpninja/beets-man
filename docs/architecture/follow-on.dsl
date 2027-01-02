workspace "Beets Man follow-on" "Target architecture for the observations requirement layer" {
    model {
        listener = person "Listener" "Browses and plays music, manages a native library, and approves replication."
        providers = softwareSystem "Metadata providers" "Configured beets providers including MusicBrainz."
        youtube = softwareSystem "YouTube embedded player" "Provides optional authorized music-video playback."
        windows = softwareSystem "Windows Installer" "Installs the desktop and approved prerequisites with WiX."

        app = softwareSystem "Beets Man" "Music library management, playback and complete desktop replicas." {
            desktop = container "Desktop app" "Hosts Library, Queue, track details, setup and playback." "Avalonia and .NET" {
                musicGrid = component "Shared music grid" "Renders a virtual continuous music result and owns grid interactions."
                viewModels = component "Desktop ViewModels" "Bind CommunityToolkit.Mvvm commands, the current result identity, and scoped UI state."
                dispatch = component "Application dispatcher" "Routes typed CQRS requests and projects scoped outcomes."
                library = component "Native library workflows" "Resolve local catalog scope, open ordered Item and Album results, inspect and retry native reads, and admit reviewed maintenance, tag effects and guided imports."
                replica = component "Replica coordinator" "Enrolls and activates a complete catalog, reconciles operations and verifies audio."
                replicaRepositories = component "Replica state repositories" "Own native bindings and mappings, agreements, outbox and apply journals, receipts, checkpoints, and conflicts. Configured source Item writes retain their approved policy and verified readback. The full configured-write review remains in the private source outbox." "LiteDB adapter"
                listenerRepositories = component "Listener state repositories" "Own accepted app ratings, batch drafts, playlist occurrence context, playback policy and recordings." "LiteDB adapter"
                jobs = component "Media workflows" "Prepare a disc or local conversion job, review metadata and publish verified results."
                mediaPublication = component "Optical media publication adapter" "Verifies a protected destination-volume object and commits the same held object without replacing existing files." "Native filesystem adapter"
                mediaJobRepository = component "Local media job repository" "Retains the reviewed source, processing choices, staged output evidence and publication state for local media work." "LiteDB adapter"
                trackDetails = component "Track Details workflows" "Uses native tag actions, app-owned playback options, and the shared metadata selection."
                metadataLookup = component "Shared metadata lookup" "Reads the effective capability and source preference. Serves CD identification, guided import and Track Details."
                player = component "Queue and playback policy" "Resolves occurrences, recording versions, checks, gain, EQ and transitions."
                extensions = component "Plugin supervisor" "Existing trusted activation, disablement, contribution validation, and recovery boundary."
                pluginProcess = component "Plugin worker IPC" "Existing correlated and versioned worker IPC; reports the end of an activation."
                video = component "Host-owned video visualization" "Owns the embed, active occurrence, and single audio source. Consumes only descriptors from a validated activation."
            }
            adapter = container "Native beets boundary" "Executes stock beets queries over a read-only snapshot, reports typed inspection and applies authorized operations to the selected native catalog and audio owners." "Native beets interfaces"
            catalog = container "Native desktop library" "The writable album, track and metadata catalog on each enrolled desktop." "beets database" {
                tags "Database"
            }
            music = container "Desktop music root" "All verified replica media and locally available source files." "File system" {
                tags "Database"
            }
            state = container "Desktop app state" "Stores bindings, identity mappings, pending edits, receipts, checkpoints and playback preferences." "LiteDB" {
                tags "Database"
            }
            snapshot = container "Recovery snapshot" "Separate disposable read-only catalog projection for setup or recovery." "Versioned snapshot" {
                tags "Database"
            }
            host = container "Registered library host" "Provides authorized enrollment and relays committed native and app-owned changes." "ASP.NET Core" {
                hostApi = component "Replica enrollment and sync API" "Authenticates library scope and routes approved native and listener operations."
                hostApply = component "Host apply and publication coordinator" "Journals approved operations, verifies owning-store results, and advances the published revision. Inbound replica operations use the verified accepted values under the receiving owner. The original author policy remains source evidence."
                hostNative = component "Host native beets adapter" "Uses the scoped native commands and approved Library API adapter for replicated native changes."
                hostRecords = component "Host record repository" "Persists and verifies app-owned ratings, playlist occurrence context, favorites and history operations and retains sync receipts."
            }
            hostCatalog = container "Host native beets catalog" "Registered host native catalog, distinct from the enrolled desktop catalog." "beets database" {
                tags "Database"
            }
            hostMusic = container "Host music root" "Native tag and file effects on the registered library's audio." "File system" {
                tags "Database"
            }
            hostState = container "Host app state" "Stores app-owned records, registration scope, pending native operations, conflict records and durable publication checkpoints." "LiteDB" {
                tags "Database"
            }
            peer = container "Another Beets Man desktop" "Runs its own writable native replica with the complete verified media." "Avalonia, beets, and application state"
            ffmpeg = container "Media worker" "Verifies the FFmpeg and FFprobe pair, reports audio capabilities, and converts selected local audio streams or captured disc audio." "FFmpeg and FFprobe processes"
            disc = container "Optical disc reader" "Reads an audio CD track layout and captures disc audio." "Platform adapter"
            videoWorker = container "Video visualization plugin worker" "Trusted version supplies source descriptors and matches through the existing plugin protocol. Runs separately from the host embed and player." ".NET plugin worker"
            package = container "Beets Man installer" "Installs the Windows app and verifies or provisions the FFmpeg and FFprobe pair used by the media worker." "WiX MSI and setup bundle"
        }

        listener -> musicGrid "Browses and acts on music in one continuous list"
        listener -> viewModels "Approves enrollment and reviews library actions and settings"
        musicGrid -> viewModels "Submits selections, sorts, activation, ratings and drag actions"
        viewModels -> dispatch "Dispatches typed requests and accepts the latest scoped result"
        dispatch -> library "Queries native results and runs reviewed native actions"
        dispatch -> replica "Enrolls or synchronizes a complete replica"
        dispatch -> jobs "Lists sources and capabilities, prepares reviewed media jobs, and dispatches approved execution and recovery"
        dispatch -> trackDetails "Opens the exact track and applies reviewed metadata or playback preferences"
        dispatch -> player "Changes the queue, exact version, or playback options"
        dispatch -> video "Switches the active occurrence to its selected video"
        library -> adapter "Submits scoped native queries, inspection and authorized Item, Album and file effects"
        library -> snapshot "Reads a disposable offline projection during setup or recovery"
        library -> replicaRepositories "Loads the active binding and scoped native identity"
        library -> listenerRepositories "Keeps local review and batch state private until the approved effects are verified"
        library -> host "Submits or resumes the exact registered ordinary batch approval after native management effects verify"
        library -> metadataLookup "Looks up guided import candidates with the selected provider and capability"
        trackDetails -> metadataLookup "Looks up metadata for the selected track or resolves a manual fallback"
        trackDetails -> library "Submits scoped native tag reads and writes"
        trackDetails -> listenerRepositories "Reads and updates track and album playback preferences"
        replica -> adapter "Creates pending native items and applies changes through the beets API"
        replica -> replicaRepositories "Records scope, apply intent, receipts, conflicts and checkpoints"
        replica -> listenerRepositories "Applies and reads back committed ordered playlists, favorites and listening history"
        replicaRepositories -> state "Persists replica collections and checkpoints"
        listenerRepositories -> state "Persists listener-owned collections and drafts"
        replica -> host "Exchanges approved changes and verified media via registered sync"
        replica -> hostApi "Negotiates scoped enrollment and exchanges native and listener operations"
        replica -> peer "Exchanges approved changes and verified media via Direct Sync"
        replica -> music "Makes verified audio available in the local replica root"
        adapter -> catalog "Reads native items, albums and tags and applies native transactions"
        adapter -> music "Reads file tags and verifies reviewed tag writes, moves, copies or separately approved deletion"
        hostApi -> hostApply "Routes authenticated operations from the registered desktop"
        hostApply -> hostNative "Applies and reads back native metadata and explicitly reviewed host file effects"
        hostApply -> hostRecords "Applies and reads back app-owned changes, records intents and advances checkpoints"
        hostNative -> hostCatalog "Applies native operations and verifies catalog readback"
        hostNative -> hostMusic "Verifies native tag writes, reviewed path effects and approved deletions"
        hostRecords -> hostState "Persists app-owned records, scope, conflicts, journals, receipts and checkpoints"
        player -> adapter "Resolves the native recording, album and file"
        player -> listenerRepositories "Restores queue, checked occurrences and playback options"
        player -> music "Plays the verified selected local file"
        player -> disc "Plays the selected optical track in Album mode"
        jobs -> disc "Reads disc layout and captures selected tracks"
        jobs -> metadataLookup "Requests disc identification against the effective preference"
        metadataLookup -> listenerRepositories "Reads the app-owned metadata source preference"
        metadataLookup -> providers "Uses the exact configured provider for a supported lookup"
        jobs -> ffmpeg "Checks capabilities and runs the approved conversion"
        jobs -> library "Hands verified tagged output to the native import workflow"
        jobs -> mediaPublication "Checks ownership and commits the approved optical publication"
        jobs -> mediaJobRepository "Reads and advances the exact reviewed media job and its output evidence"
        mediaJobRepository -> state "Persists local job revisions and publication checkpoints"
        video -> extensions "Requests a match under the exact enabled activation and recording occurrence"
        extensions -> pluginProcess "Starts and supervises the trusted version and stops it on retirement or disablement"
        pluginProcess -> videoWorker "Sends the correlated versioned request over bounded IPC"
        videoWorker -> pluginProcess "Returns a bounded descriptor for the exact request or loses its activation on exit"
        pluginProcess -> extensions "Reports validated contributions and activation failures"
        extensions -> video "Supplies an active descriptor or removes it on disablement, timeout or worker exit"
        video -> youtube "Embeds the authorized video and observes player state"
        video -> player "Coordinates a single active audio source"
        listener -> package "Installs or upgrades the Windows desktop"
        package -> windows "Installs app packages and verified prerequisites"
        package -> ffmpeg "Provisions the selected verified payload when necessary"
        !include follow-on-litedb-entities.dsl
    }

    views {
        systemContext app "FollowOnContext" "Beets Man and the external services and operator in the follow-on scope" {
            include *
            autolayout lr
        }
        container app "FollowOnContainers" "Desktop native catalog, application state and complete replica boundaries" {
            include *
            autolayout lr
        }
        component desktop "FollowOnDesktopComponents" "Shared music grid and typed application boundaries" {
            include *
            autolayout lr
        }
        component host "RegisteredHostComponents" "Native host and listener record publication boundaries" {
            include *
            autolayout lr
        }
        dynamic desktop "ContinuousMusicGrid" "A library result is scrolled and selected as one continuous result" {
            musicGrid -> viewModels "Requests the selected filter, sort and grouping"
            viewModels -> dispatch "Opens the stable result and reads a row range"
            dispatch -> library "Returns ordered rows and complete group boundaries for the same result"
            library -> adapter "Queries against the active native catalog"
            musicGrid -> viewModels "Selects or drags a group including rows outside the viewport"
            viewModels -> dispatch "Submits the exact result identity and selected row keys"
            autolayout lr
        }
        dynamic desktop "MixedLibraryBatchPublication" "Approve, verify, and settle the exact mixed library batch" {
            viewModels -> dispatch "Approve the ordered batch and reviewed revision"
            dispatch -> library "Commit or resume the exact original seal and operation"
            library -> listenerRepositories "Reopen the exact Direct admission and private batch without a fresh stock read while preflight is pending"
            library -> listenerRepositories "Revert only the still-private batch and release its eligible agreement-owned copies"
            library -> listenerRepositories "Record entry into native work before authorizing owner effects"
            library -> adapter "Read or apply every authorized native effect under the original child operation"
            library -> replicaRepositories "Record verified native readbacks while withholding their delivery positions"
            library -> host "When using a registered legacy owner, submit the ordinary subset after all native readbacks verify"
            library -> listenerRepositories "Settle local ordinary effects, native release and the final receipt in one desktop transaction"
        }

        dynamic desktop "NativeReplicaApply" "Replica applies approved metadata and then makes verified media available" {
            replica -> peer "Checks full-library consent and requests a pinned baseline or change"
            replica -> replicaRepositories "Records durable apply intent and the source operation identity"
            replica -> adapter "For a native record, creates or updates metadata, including pending audio"
            adapter -> catalog "Commits via beets and reads back the native state"
            replica -> listenerRepositories "For a listener-owned record, commits and reads back the playlist, favorite or history change"
            replica -> replicaRepositories "Persists the verified outcome and advances the checkpoint"
            replica -> peer "Acknowledges the verified result and resumes missing audio transfer"
            replica -> music "Publishes verified bytes under the receiving root"
            autolayout lr
        }
        dynamic host "RegisteredReplicaPublish" "Registered-host native and listener effects are published after owning-store readback" {
            replica -> hostApi "Submits the approved operation and its stable identity"
            hostApi -> hostApply "Checks the current agreement and authenticates the library scope"
            hostApply -> hostRecords "Stores durable apply intent"
            hostApply -> hostNative "For native changes, applies the approved catalog or file operation"
            hostNative -> hostCatalog "Reads back the committed native record"
            hostNative -> hostMusic "Reads back approved file effects when required"
            hostApply -> hostRecords "For listener changes, applies and reads back app-owned records"
            hostRecords -> hostState "Commits verified receipt and advances its published checkpoint"
            hostApi -> hostApply "Reads the durable result for acknowledgment"
            autolayout lr
        }
        dynamic desktop "SharedMetadataSelection" "CD, guided import, and Track Details use the same metadata selection" {
            jobs -> metadataLookup "Requests disc identification"
            library -> metadataLookup "Requests a guided import match"
            trackDetails -> metadataLookup "Requests a lookup for the exact native recording"
            metadataLookup -> listenerRepositories "Reads one effective preference"
            metadataLookup -> providers "Uses a supported remote operation only for a selected capable provider"
            autolayout lr
        }
        dynamic desktop "VideoExtensionRecovery" "Use a validated plugin activation and recover the same audio occurrence" {
            dispatch -> video "Open a video for the exact active occurrence"
            video -> extensions "Request a descriptor from the enabled trusted activation"
            extensions -> pluginProcess "Use the existing supervisor and worker lifetime"
            pluginProcess -> videoWorker "Send the scoped request"
            videoWorker -> pluginProcess "Return a descriptor through versioned IPC"
            pluginProcess -> extensions "Report a validated descriptor"
            extensions -> video "Deliver the current activation's contribution"
            video -> youtube "Render the authorized embed in the desktop"
            video -> player "Transfer sole playback authority to the supported embed"
            pluginProcess -> extensions "Report worker exit or retire a disabled activation"
            extensions -> video "Remove the contribution and discard late results"
            video -> player "Retain or restore usable local playback for the exact current occurrence"
            autolayout lr
        }
        !include follow-on-litedb-views.dsl
    }
}
