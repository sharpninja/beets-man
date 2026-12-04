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
                library = component "Native library workflows" "Resolve profiles, browse native results, and review edits and imports."
                replica = component "Replica coordinator" "Enrolls and activates a complete catalog, reconciles operations and verifies audio."
                replicaRepositories = component "Replica state repositories" "Own native bindings and mappings, agreements, outbox and apply journals, receipts, checkpoints, and conflicts." "LiteDB adapter"
                listenerRepositories = component "Listener state repositories" "Own batch drafts, playlist and queue occurrences, playback profiles, and recording links and preferences." "LiteDB adapter"
                jobs = component "Media workflows" "Prepare a disc or local conversion job, review metadata and publish verified results."
                player = component "Queue and playback policy" "Resolves occurrences, recording versions, checks, gain, EQ and transitions."
                video = component "Video visualization" "Uses occurrence-scoped matching and coordinates an exclusive audio handoff."
            }
            adapter = container "Native beets boundary" "Uses native commands for ordinary operations and an approved Library API adapter for metadata-only creation and replication." "Native beets interfaces"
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
            host = container "Registered library host" "Provides authorized enrollment and relays committed native changes to registered desktops." "ASP.NET Core"
            peer = container "Another Beets Man desktop" "Runs its own writable native replica with the complete verified media." "Avalonia, beets, and application state"
            ffmpeg = container "Media worker" "Reports capabilities and converts selected local audio streams or captured disc audio." "FFmpeg process"
            disc = container "Optical disc reader" "Reads an audio CD track layout and captures disc audio." "Platform adapter"
            package = container "Beets Man installer" "Installs the Windows app and provisions FFmpeg when a usable installation is absent." "WiX MSI and setup bundle"
        }

        listener -> musicGrid "Browses and acts on music in one continuous list"
        listener -> viewModels "Approves enrollment and reviews library actions and settings"
        musicGrid -> viewModels "Submits selections, sorts, activation, ratings and drag actions"
        viewModels -> dispatch "Dispatches typed requests and accepts the latest scoped result"
        dispatch -> library "Queries native results and runs reviewed native actions"
        dispatch -> replica "Enrolls or synchronizes a complete replica"
        dispatch -> jobs "Runs an approved media job"
        dispatch -> player "Changes the queue, exact version, or playback options"
        dispatch -> video "Switches the active occurrence to its selected video"
        library -> adapter "Discovers configuration and reads or updates native records"
        library -> snapshot "Reads a disposable offline projection during setup or recovery"
        library -> replicaRepositories "Loads the active binding and scoped native identity"
        library -> listenerRepositories "Loads and persists app-owned review drafts"
        replica -> adapter "Creates pending native items and applies changes through the beets API"
        replica -> replicaRepositories "Records scope, apply intent, receipts, conflicts and checkpoints"
        replicaRepositories -> state "Persists replica collections and checkpoints"
        listenerRepositories -> state "Persists listener-owned collections and drafts"
        replica -> host "Exchanges approved changes and verified media via registered sync"
        replica -> peer "Exchanges approved changes and verified media via Direct Sync"
        replica -> music "Makes verified audio available in the local replica root"
        adapter -> catalog "Reads native items, albums and tags and applies native transactions"
        player -> adapter "Resolves the native recording, album and file"
        player -> listenerRepositories "Restores queue, checked occurrences and playback options"
        player -> music "Plays the verified selected local file"
        player -> disc "Plays the selected optical track in Album mode"
        jobs -> disc "Reads disc layout and captures selected tracks"
        jobs -> providers "Requests candidates through the configured metadata source"
        jobs -> ffmpeg "Checks capabilities and runs the approved conversion"
        jobs -> library "Hands verified tagged output to the native import workflow"
        video -> youtube "Embeds the authorized video and observes player state"
        video -> player "Coordinates a single active audio source"
        listener -> package "Installs or upgrades the Windows desktop"
        package -> windows "Installs app packages and verified prerequisites"
        package -> ffmpeg "Provisions the selected verified payload when necessary"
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
        dynamic desktop "ContinuousMusicGrid" "A library result is scrolled and selected as one continuous result" {
            musicGrid -> viewModels "Requests the selected filter, sort and grouping"
            viewModels -> dispatch "Opens the stable result and reads a row range"
            dispatch -> library "Returns ordered rows and complete group boundaries for the same result"
            library -> adapter "Queries against the active native catalog"
            musicGrid -> viewModels "Selects or drags a group including rows outside the viewport"
            viewModels -> dispatch "Submits the exact result identity and selected row keys"
            autolayout lr
        }
        dynamic desktop "NativeReplicaApply" "Replica applies approved metadata and then makes verified media available" {
            replica -> peer "Checks full-library consent and requests a pinned baseline or change"
            replica -> replicaRepositories "Records durable apply intent and the source operation identity"
            replica -> adapter "Creates or updates native records, with missing audio represented explicitly"
            adapter -> catalog "Commits via beets and reads back the native state"
            replica -> replicaRepositories "Persists the verified outcome and advances the checkpoint"
            replica -> peer "Acknowledges the verified result and resumes missing audio transfer"
            replica -> music "Publishes verified bytes under the receiving root"
            autolayout lr
        }
    }
}
