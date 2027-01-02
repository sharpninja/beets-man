# C4 views exported from Structurizr

Generated from [workspace.dsl](workspace.dsl) using the pinned 2026.09.19-noble image. The [architecture guide](README.md) contains code-level views and decisions.

## SystemContext

```mermaid
graph LR
  linkStyle default fill:#ffffff

  subgraph diagram ["System Context View: Beets Man"]
    style diagram fill:#ffffff,stroke:#ffffff

    1["<div style='font-weight: bold'>Listener and library operator</div><div style='font-size: 70%; margin-top: 0px'>[Person]</div>"]
    style 1 fill:#ffffff,stroke:#444444,color:#444444
    2["<div style='font-weight: bold'>beets</div><div style='font-size: 70%; margin-top: 0px'>[Software System]</div><div style='font-size: 80%; margin-top:10px'>Owns music tagging,<br />organization, and the source<br />catalog.</div>"]
    style 2 fill:#ffffff,stroke:#444444,color:#444444
    3["<div style='font-weight: bold'>MusicBrainz</div><div style='font-size: 70%; margin-top: 0px'>[Software System]</div><div style='font-size: 80%; margin-top:10px'>Supplies candidate release<br />identities and metadata for<br />guided import.</div>"]
    style 3 fill:#ffffff,stroke:#444444,color:#444444
    4["<div style='font-weight: bold'>Syncthing</div><div style='font-size: 70%; margin-top: 0px'>[Software System]</div><div style='font-size: 80%; margin-top:10px'>Moves media files between the<br />host and registered replicas.</div>"]
    style 4 fill:#ffffff,stroke:#444444,color:#444444
    6["<div style='font-weight: bold'>Operating system</div><div style='font-size: 70%; margin-top: 0px'>[Software System]</div><div style='font-size: 80%; margin-top:10px'>Provides local credentials,<br />certificates, preferences<br />paths, windows, hotkeys, and<br />audio output.</div>"]
    style 6 fill:#ffffff,stroke:#444444,color:#444444
    7["<div style='font-weight: bold'>Beets Man</div><div style='font-size: 70%; margin-top: 0px'>[Software System]</div><div style='font-size: 80%; margin-top:10px'>Desktop music playback,<br />library management, and peer<br />synchronization.</div>"]
    style 7 fill:#ffffff,stroke:#444444,color:#444444

    1-. "<div>Uses</div><div style='font-size: 70%'></div>" .->7
    7-. "<div>Uses playback, hotkeys, and<br />credential services</div><div style='font-size: 70%'></div>" .->6
    7-. "<div>Runs journaled library<br />operations</div><div style='font-size: 70%'></div>" .->2
    7-. "<div>Looks up release metadata for<br />album review when matching is<br />enabled</div><div style='font-size: 70%'>[HTTPS JSON]</div>" .->3
    7-. "<div>Uses authenticated REST and<br />device events</div><div style='font-size: 70%'></div>" .->4

  end
```

## Containers

```mermaid
graph LR
  linkStyle default fill:#ffffff

  subgraph diagram ["Container View: Beets Man"]
    style diagram fill:#ffffff,stroke:#ffffff

    1["<div style='font-weight: bold'>Listener and library operator</div><div style='font-size: 70%; margin-top: 0px'>[Person]</div>"]
    style 1 fill:#ffffff,stroke:#444444,color:#444444
    2["<div style='font-weight: bold'>beets</div><div style='font-size: 70%; margin-top: 0px'>[Software System]</div><div style='font-size: 80%; margin-top:10px'>Owns music tagging,<br />organization, and the source<br />catalog.</div>"]
    style 2 fill:#ffffff,stroke:#444444,color:#444444
    3["<div style='font-weight: bold'>MusicBrainz</div><div style='font-size: 70%; margin-top: 0px'>[Software System]</div><div style='font-size: 80%; margin-top:10px'>Supplies candidate release<br />identities and metadata for<br />guided import.</div>"]
    style 3 fill:#ffffff,stroke:#444444,color:#444444
    4["<div style='font-weight: bold'>Syncthing</div><div style='font-size: 70%; margin-top: 0px'>[Software System]</div><div style='font-size: 80%; margin-top:10px'>Moves media files between the<br />host and registered replicas.</div>"]
    style 4 fill:#ffffff,stroke:#444444,color:#444444
    6["<div style='font-weight: bold'>Operating system</div><div style='font-size: 70%; margin-top: 0px'>[Software System]</div><div style='font-size: 80%; margin-top:10px'>Provides local credentials,<br />certificates, preferences<br />paths, windows, hotkeys, and<br />audio output.</div>"]
    style 6 fill:#ffffff,stroke:#444444,color:#444444

    subgraph 7 ["Beets Man"]
      style 7 fill:#ffffff,stroke:#444444,color:#444444

      46["<div style='font-weight: bold'>Desktop state</div><div style='font-size: 70%; margin-top: 0px'>[Container: LiteDB]</div><div style='font-size: 80%; margin-top:10px'>Cache, preferences, queue,<br />drafts, pending library<br />batches, and cursors.</div>"]
      style 46 fill:#ffffff,stroke:#444444,color:#444444
      47["<div style='font-weight: bold'>Library host</div><div style='font-size: 70%; margin-top: 0px'>[Container: ASP.NET Core and .NET 10]</div><div style='font-size: 80%; margin-top:10px'>Authenticated HTTP API and<br />owner of synchronized<br />application state.</div>"]
      style 47 fill:#ffffff,stroke:#444444,color:#444444
      73["<div style='font-weight: bold'>Host state</div><div style='font-size: 70%; margin-top: 0px'>[Container: LiteDB]</div><div style='font-size: 80%; margin-top:10px'>Registrations, beets job<br />journal, catalog, shared<br />preferences, and notification<br />delivery.</div>"]
      style 73 fill:#ffffff,stroke:#444444,color:#444444
      74["<div style='font-weight: bold'>Plugin worker processes</div><div style='font-size: 70%; margin-top: 0px'>[Container: .NET 10 and versioned IPC]</div><div style='font-size: 80%; margin-top:10px'>Runs trusted local extensions<br />with desktop-user OS<br />permissions.</div>"]
      style 74 fill:#ffffff,stroke:#444444,color:#444444
      75["<div style='font-weight: bold'>Optional playback CLI process</div><div style='font-size: 70%; margin-top: 0px'>[Container: Process and structured stdio]</div><div style='font-size: 80%; margin-top:10px'>User-selected player or<br />adapter.</div>"]
      style 75 fill:#ffffff,stroke:#444444,color:#444444
      8["<div style='font-weight: bold'>Desktop app</div><div style='font-size: 70%; margin-top: 0px'>[Container: Avalonia 12 and .NET 10]</div><div style='font-size: 80%; margin-top:10px'>Local browsing, playback,<br />configuration, and user<br />actions.</div>"]
      style 8 fill:#ffffff,stroke:#444444,color:#444444
    end

    47-. "<div>Forwards active Android peer<br />state</div><div style='font-size: 70%'></div>" .->8
    1-. "<div>Uses</div><div style='font-size: 70%'></div>" .->8
    8-. "<div>Uses playback, hotkeys, and<br />credential services</div><div style='font-size: 70%'></div>" .->6
    47-. "<div>Reads configured credentials<br />and the TLS certificate from<br />local OS stores</div><div style='font-size: 70%'></div>" .->6
    8-. "<div>Sends authenticated commands<br />and sync requests</div><div style='font-size: 70%'>[HTTPS JSON]</div>" .->47
    8-. "<div>Discovers nearby instances<br />and exchanges mutually<br />approved records and audio<br />directly</div><div style='font-size: 70%'>[DNS-SD and authenticated TLS]</div>" .->8
    8-. "<div>Reads and commits desktop<br />state</div><div style='font-size: 70%'></div>" .->46
    8-. "<div>Exchanges telemetry,<br />declarations, commands, and<br />log events</div><div style='font-size: 70%'>[Versioned IPC]</div>" .->74
    8-. "<div>Invokes configured playback<br />actions</div><div style='font-size: 70%'></div>" .->75
    47-. "<div>Commits host state and<br />delivery state</div><div style='font-size: 70%'></div>" .->73
    47-. "<div>Runs journaled library<br />operations</div><div style='font-size: 70%'></div>" .->2
    47-. "<div>Looks up release metadata for<br />album review when matching is<br />enabled</div><div style='font-size: 70%'>[HTTPS JSON]</div>" .->3
    47-. "<div>Uses authenticated REST and<br />device events</div><div style='font-size: 70%'></div>" .->4

  end
```

## DesktopComponents

```mermaid
graph LR
  linkStyle default fill:#ffffff

  subgraph diagram ["Component View: Beets Man - Desktop app"]
    style diagram fill:#ffffff,stroke:#ffffff

    6["<div style='font-weight: bold'>Operating system</div><div style='font-size: 70%; margin-top: 0px'>[Software System]</div><div style='font-size: 80%; margin-top:10px'>Provides local credentials,<br />certificates, preferences<br />paths, windows, hotkeys, and<br />audio output.</div>"]
    style 6 fill:#ffffff,stroke:#444444,color:#444444

    subgraph 7 ["Beets Man"]
      style 7 fill:#ffffff,stroke:#444444,color:#444444

      subgraph 8 ["Desktop app"]
        style 8 fill:#ffffff,stroke:#444444,color:#444444

        10["<div style='font-weight: bold'>Avalonia dispatcher adapter</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Applies all<br />application-driven<br />presentation updates on<br />UIThread.</div>"]
        style 10 fill:#ffffff,stroke:#444444,color:#444444
        11["<div style='font-weight: bold'>Presentation projection</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Owns active ViewModels,<br />shares playback state,<br />projects the latest<br />navigation and music result,<br />refreshes visible PC mirrors<br />independently of confirmed<br />Android transfers, and<br />delivers live alerts using<br />effective notification<br />settings.</div>"]
        style 11 fill:#ffffff,stroke:#444444,color:#444444
        12["<div style='font-weight: bold'>Shared music grid</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Provides continuous virtual<br />scrolling, column gestures,<br />rating controls, occurrence<br />selection, drag, and<br />supported reorder for each<br />music surface.</div>"]
        style 12 fill:#ffffff,stroke:#444444,color:#444444
        13["<div style='font-weight: bold'>Music grid result index</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Owns in-memory ordered rows,<br />group bounds and stable<br />result identities for<br />catalog, draft and Queue<br />surfaces. Rejects ranges and<br />selections from superseded<br />results.</div>"]
        style 13 fill:#ffffff,stroke:#444444,color:#444444
        14["<div style='font-weight: bold'>Library batch ViewModel</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Projects the toggle, stage<br />receipts from library edits,<br />ordered review, commit<br />recovery, revert, and guided<br />import decisions.</div>"]
        style 14 fill:#ffffff,stroke:#444444,color:#444444
        15["<div style='font-weight: bold'>CQRS and Unit of Work</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Dispatches typed commands and<br />queries to exactly one<br />handler and returns a typed<br />outcome. Coordinates writes<br />by state owner.</div>"]
        style 15 fill:#ffffff,stroke:#444444,color:#444444
        16["<div style='font-weight: bold'>Desktop bootstrap</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Composes first-run and repair<br />commands, waits for the<br />explicit interactive setup<br />choice, and opens the active<br />workspace when configuration<br />is ready. Checkpoints<br />playback before releasing its<br />resources.</div>"]
        style 16 fill:#ffffff,stroke:#444444,color:#444444
        17["<div style='font-weight: bold'>Local configuration and settings</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Loads appsettings.json and<br />returns a JSON error location<br />for repair. Resolves<br />Appearance, playback, and<br />notification preferences.<br />Desktop-local UI whitespace<br />supplies the shared desktop<br />layout resources. Previews<br />reset against the local and<br />last-known shared layers.</div>"]
        style 17 fill:#ffffff,stroke:#444444,color:#444444
        18["<div style='font-weight: bold'>Shortcut settings</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Resolves the active dialog<br />and views in precedence<br />order, commits contextual<br />overrides, and coordinates<br />opt-in system playback<br />registrations through a<br />platform port.</div>"]
        style 18 fill:#ffffff,stroke:#444444,color:#444444
        19["<div style='font-weight: bold'>Windows playback keys</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Owns registered user32<br />hotkeys and delivers accepted<br />activations from a background<br />message thread without<br />creating a window.</div>"]
        style 19 fill:#ffffff,stroke:#444444,color:#444444
        20["<div style='font-weight: bold'>Linux playback keys</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Owns an approved XDG<br />GlobalShortcuts session,<br />reads actual trigger<br />descriptions, and removes<br />revoked registrations.</div>"]
        style 20 fill:#ffffff,stroke:#444444,color:#444444
        21["<div style='font-weight: bold'>Catalog queries</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Reads indexed personal and<br />selected peer catalog<br />projections and applies the<br />originating desktop's pending<br />maintenance and rating<br />changes. Sorts and groups<br />complete filtered music<br />results. Resolves playback<br />from committed paths.</div>"]
        style 21 fill:#ffffff,stroke:#444444,color:#444444
        22["<div style='font-weight: bold'>Track rating handler</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Reads the effective track<br />rating and routes<br />revision-pinned edits to the<br />standalone catalog,<br />authenticated host or local<br />library batch.</div>"]
        style 22 fill:#ffffff,stroke:#444444,color:#444444
        23["<div style='font-weight: bold'>Playlist workspace</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Maintains ordered drafts,<br />publishes standalone or<br />hosted playlist versions, and<br />retains the exact save<br />receipt. Replays pending<br />saves and preserves drafts<br />after revision conflicts.</div>"]
        style 23 fill:#ffffff,stroke:#444444,color:#444444
        24["<div style='font-weight: bold'>Local library batch control</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Stores private changes and<br />the approved revision.<br />Standalone approval publishes<br />final rating, playlist, and<br />favorite values in one<br />transaction. Revert discards<br />local entries after<br />withdrawing any pending<br />approval.</div>"]
        style 24 fill:#ffffff,stroke:#444444,color:#444444
        25["<div style='font-weight: bold'>Library maintenance handlers</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Loads exact organization or<br />removal previews. Routes a<br />confirmation to the<br />registered host or preserves<br />the reviewed selection,<br />paths, and mode in the local<br />batch.</div>"]
        style 25 fill:#ffffff,stroke:#444444,color:#444444
        26["<div style='font-weight: bold'>Private import staging</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Keeps verified,<br />operation-scoped import<br />copies outside the music<br />tree. Reclaims unadmitted or<br />retired copies from<br />persistent claims.</div>"]
        style 26 fill:#ffffff,stroke:#444444,color:#444444
        27["<div style='font-weight: bold'>Playback coordinator</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Owns the active queue,<br />transport, and two<br />independently cueable decks.<br />Advances automatic<br />transitions from the outgoing<br />audio clock and restores an<br />opted-in saved playlist on<br />startup.</div>"]
        style 27 fill:#ffffff,stroke:#444444,color:#444444
        28["<div style='font-weight: bold'>SoundFlow strategy</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Owns two independently<br />cueable decks and processes<br />blend, master volume, and EQ.<br />Captures a bounded post-mix<br />window for waveform and<br />spectrum analysis outside the<br />render callback.</div>"]
        style 28 fill:#ffffff,stroke:#444444,color:#444444
        29["<div style='font-weight: bold'>External CLI strategy</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Runs one-shot actions with<br />separate process arguments or<br />owns one correlated JSON<br />session. Projects bounded<br />worker replies into<br />single-deck playback state.</div>"]
        style 29 fill:#ffffff,stroke:#444444,color:#444444
        30["<div style='font-weight: bold'>Local CLI profiles</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Lists saved profile<br />identities and display<br />metadata. Validates versioned<br />action and reply mappings.<br />Saves a YAML profile at its<br />expected revision.</div>"]
        style 30 fill:#ffffff,stroke:#444444,color:#444444
        31["<div style='font-weight: bold'>Plugin supervisor</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Reconciles trusted enabled<br />versions, starts workers<br />outside workspace commands,<br />and removes contributions<br />when a worker exits or is<br />retired.</div>"]
        style 31 fill:#ffffff,stroke:#444444,color:#444444
        32["<div style='font-weight: bold'>Local plugin packages</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Acquires a desktop selection,<br />validates the archive and<br />manifest, and retains the<br />exact private bytes by<br />digest.</div>"]
        style 32 fill:#ffffff,stroke:#444444,color:#444444
        33["<div style='font-weight: bold'>Plugin worker IPC</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Starts a pinned .NET worker<br />in a private workspace and<br />validates its correlated<br />versioned greeting before<br />exposing descriptors.</div>"]
        style 33 fill:#ffffff,stroke:#444444,color:#444444
        34["<div style='font-weight: bold'>Visualization session</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Selects Waveform, Spectrum,<br />or an exact ready worker<br />activation and projects fresh<br />bounded frames independently<br />of transport.</div>"]
        style 34 fill:#ffffff,stroke:#444444,color:#444444
        35["<div style='font-weight: bold'>Host library client</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Reads and writes authorized<br />host configuration, submits<br />library commands, controls<br />registered PC mirrors,<br />prepares and publishes<br />Android exports, and reads<br />and retries verified transfer<br />checkpoints over HTTPS.</div>"]
        style 35 fill:#ffffff,stroke:#444444,color:#444444
        36["<div style='font-weight: bold'>Android arrival monitor</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Uses a fresh baseline after<br />any feed interruption and<br />dispatches current registered<br />Android arrivals through the<br />existing shell command.</div>"]
        style 36 fill:#ffffff,stroke:#444444,color:#444444
        37["<div style='font-weight: bold'>Record sync client</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Registers the provisioned<br />desktop and exposes the<br />roster. Applies incremental<br />pages and pinned replacement<br />snapshots, then acknowledges<br />the durable checkpoint.<br />Exposes offline<br />named-playlist comparisons at<br />the confirmed host revision<br />and records local resolution<br />choices for replay.</div>"]
        style 37 fill:#ffffff,stroke:#444444,color:#444444
        38["<div style='font-weight: bold'>Listening record outbox</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Commits standalone favorites<br />and stable plays or stages<br />them for a configured host.<br />Private favorite edits stay<br />in the current batch. The<br />host outbox replays pinned<br />requests and preserves<br />conflicting drafts.</div>"]
        style 38 fill:#ffffff,stroke:#444444,color:#444444
        39["<div style='font-weight: bold'>Direct peer discovery</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Advertises and browses<br />opted-in Beets Man desktops<br />on the local link and returns<br />untrusted endpoint<br />candidates.</div>"]
        style 39 fill:#ffffff,stroke:#444444,color:#444444
        40["<div style='font-weight: bold'>Direct peer agreements</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Reviews the exact library and<br />permissions, verifies both<br />identity-bound decisions, and<br />persists the agreement or its<br />revocation.</div>"]
        style 40 fill:#ffffff,stroke:#444444,color:#444444
        41["<div style='font-weight: bold'>Direct peer channel</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Verifies the peer identity,<br />binds the channel to an<br />active agreement, and carries<br />versioned approval, record,<br />and audio messages.</div>"]
        style 41 fill:#ffffff,stroke:#444444,color:#444444
        42["<div style='font-weight: bold'>Direct peer replication</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Stages the selected library<br />baseline, exchanges committed<br />local operations, and<br />preserves competing versions<br />for explicit resolution.</div>"]
        style 42 fill:#ffffff,stroke:#444444,color:#444444
        43["<div style='font-weight: bold'>Direct peer audio</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Receives approved missing<br />audio into a chosen local<br />folder, verifies its bytes,<br />and retains the durable<br />transfer receipt.</div>"]
        style 43 fill:#ffffff,stroke:#444444,color:#444444
        44["<div style='font-weight: bold'>Desktop repositories</div><div style='font-size: 70%; margin-top: 0px'>[Component: LiteDB adapter]</div><div style='font-size: 80%; margin-top:10px'>Maps owned desktop state and<br />materialized catalog queries<br />to local LiteDB collections.<br />Runs atomic local writes.</div>"]
        style 44 fill:#ffffff,stroke:#444444,color:#444444
        45["<div style='font-weight: bold'>Logging adapter</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>ILogger scopes, local<br />filters, rolling retention,<br />redacted diagnostics, and the<br />effective log-folder handoff.</div>"]
        style 45 fill:#ffffff,stroke:#444444,color:#444444
        9["<div style='font-weight: bold'>Presentation boundary</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Avalonia binds MVVM Toolkit<br />ViewModels, typed CQRS<br />commands, adaptive Settings<br />navigation, and the wait<br />cursor for logically blocked<br />scopes.</div>"]
        style 9 fill:#ffffff,stroke:#444444,color:#444444
      end

      46["<div style='font-weight: bold'>Desktop state</div><div style='font-size: 70%; margin-top: 0px'>[Container: LiteDB]</div><div style='font-size: 80%; margin-top:10px'>Cache, preferences, queue,<br />drafts, pending library<br />batches, and cursors.</div>"]
      style 46 fill:#ffffff,stroke:#444444,color:#444444
      47["<div style='font-weight: bold'>Library host</div><div style='font-size: 70%; margin-top: 0px'>[Container: ASP.NET Core and .NET 10]</div><div style='font-size: 80%; margin-top:10px'>Authenticated HTTP API and<br />owner of synchronized<br />application state.</div>"]
      style 47 fill:#ffffff,stroke:#444444,color:#444444
      74["<div style='font-weight: bold'>Plugin worker processes</div><div style='font-size: 70%; margin-top: 0px'>[Container: .NET 10 and versioned IPC]</div><div style='font-size: 80%; margin-top:10px'>Runs trusted local extensions<br />with desktop-user OS<br />permissions.</div>"]
      style 74 fill:#ffffff,stroke:#444444,color:#444444
      75["<div style='font-weight: bold'>Optional playback CLI process</div><div style='font-size: 70%; margin-top: 0px'>[Container: Process and structured stdio]</div><div style='font-size: 80%; margin-top:10px'>User-selected player or<br />adapter.</div>"]
      style 75 fill:#ffffff,stroke:#444444,color:#444444
    end

    16-. "<div>Supplies a single mode gate<br />to the queue, playlist, tag,<br />import, organize and removal<br />handlers</div><div style='font-size: 70%'></div>" .->24
    16-. "<div>Binds the registered HTTPS<br />endpoint and credentials to<br />library, replication, and<br />Sync requests</div><div style='font-size: 70%'></div>" .->35
    16-. "<div>Starts one independent<br />refresh loop for the<br />registered desktop and joins<br />it before closing the store</div><div style='font-size: 70%'></div>" .->37
    16-. "<div>Starts one registered feed<br />after the shell and Sync<br />ViewModels activate and<br />cancels it on shutdown</div><div style='font-size: 70%'></div>" .->36
    16-. "<div>Starts or stops local<br />advertisements and browse<br />with the desktop lifecycle</div><div style='font-size: 70%'></div>" .->39
    15-. "<div>Queries discovered instances<br />and updates local<br />discoverability</div><div style='font-size: 70%'></div>" .->39
    15-. "<div>Reviews, approves, refuses or<br />revokes an exact direct<br />agreement</div><div style='font-size: 70%'></div>" .->40
    39-. "<div>Reads and compares the saved<br />local discovery preference</div><div style='font-size: 70%'></div>" .->44
    39-. "<div>Advertises the endpoint after<br />its TLS listener opens</div><div style='font-size: 70%'></div>" .->41
    15-. "<div>Starts a selected baseline,<br />reads conflicts and progress,<br />and verifies selected catalog<br />command scope</div><div style='font-size: 70%'></div>" .->42
    15-. "<div>Reviews audio transfer scope<br />and reads its progress</div><div style='font-size: 70%'></div>" .->43
    40-. "<div>Verifies proof of peer<br />identity and exchanges<br />approval and revocation</div><div style='font-size: 70%'></div>" .->41
    40-. "<div>Persists scoped peer<br />identities, decisions, active<br />permissions and revocations</div><div style='font-size: 70%'></div>" .->44
    40-. "<div>Creates or uses a local key<br />through the platform<br />credential boundary</div><div style='font-size: 70%'></div>" .->6
    42-. "<div>Exchanges a verified baseline<br />and pages of committed<br />changes</div><div style='font-size: 70%'></div>" .->41
    42-. "<div>Checks the current agreement<br />before record effects</div><div style='font-size: 70%'></div>" .->40
    42-. "<div>Commits records, receipts and<br />checkpoints together and<br />persists competing versions</div><div style='font-size: 70%'></div>" .->44
    22-. "<div>Enqueues rating edits from<br />either desktop under the<br />verified shared catalog<br />binding</div><div style='font-size: 70%'></div>" .->42
    23-. "<div>Publishes eligible saves with<br />committed entry order from<br />either selected desktop<br />catalog</div><div style='font-size: 70%'></div>" .->42
    24-. "<div>Publishes eligible batch<br />operations only with the<br />local approved commit</div><div style='font-size: 70%'></div>" .->42
    38-. "<div>Publishes favorites and<br />stable play identities from<br />either desktop under its<br />selected direct agreement</div><div style='font-size: 70%'></div>" .->42
    43-. "<div>Offers or retrieves<br />authorized content and<br />resumes verified ranges</div><div style='font-size: 70%'></div>" .->41
    43-. "<div>Checks the agreed audio<br />direction before accepting or<br />publishing file data</div><div style='font-size: 70%'></div>" .->40
    43-. "<div>Stores approved destinations,<br />transfer progress and locally<br />received file ownership</div><div style='font-size: 70%'></div>" .->44
    44-. "<div>Queries collections and<br />commits local transactions</div><div style='font-size: 70%'></div>" .->46
    15-. "<div>Resolves preferences</div><div style='font-size: 70%'></div>" .->17
    15-. "<div>Lists saved profiles, loads<br />the selected profile,<br />validates, and saves an<br />editable profile</div><div style='font-size: 70%'></div>" .->30
    15-. "<div>Queries Library views and<br />validates playable selections</div><div style='font-size: 70%'></div>" .->21
    9-. "<div>Hosts the same grid with<br />surface-specific columns and<br />available actions</div><div style='font-size: 70%'></div>" .->12
    12-. "<div>Supplies sort, range, rating,<br />activation, selection, and<br />drag intents</div><div style='font-size: 70%'></div>" .->11
    12-. "<div>Reads an accepted draft or<br />Queue result and resolves<br />occurrence selection locally</div><div style='font-size: 70%'></div>" .->13
    11-. "<div>Submits the current music<br />result intent through typed<br />requests</div><div style='font-size: 70%'></div>" .->15
    15-. "<div>Opens a result, reads a<br />range, or resolves complete<br />selection</div><div style='font-size: 70%'></div>" .->13
    13-. "<div>Reads scoped ordered rows and<br />checks the catalog and staged<br />revisions</div><div style='font-size: 70%'></div>" .->21
    21-. "<div>Reads indexed catalog,<br />availability, and the scoped<br />maintenance effects on one<br />store lane</div><div style='font-size: 70%'></div>" .->44
    15-. "<div>Reads or changes the selected<br />track's nullable rating</div><div style='font-size: 70%'></div>" .->22
    22-. "<div>Reads the rating and commits<br />standalone changes with their<br />operation receipts</div><div style='font-size: 70%'></div>" .->44
    22-. "<div>Stages the revision-pinned<br />rating and its prior value</div><div style='font-size: 70%'></div>" .->24
    22-. "<div>Submits one authenticated<br />track rating when batch mode<br />is off</div><div style='font-size: 70%'></div>" .->35
    15-. "<div>Starts a draft, changes<br />order, or saves a playlist</div><div style='font-size: 70%'></div>" .->23
    23-. "<div>Stores drafts, exact save<br />payloads, receipts, and<br />conflicts. Reads pending<br />named saves for the<br />registered origin.</div><div style='font-size: 70%'></div>" .->44
    15-. "<div>Reads mode and review,<br />controls the toggle, and<br />resolves the approved or<br />reverted revision</div><div style='font-size: 70%'></div>" .->24
    9-. "<div>Binds batch-mode, approval,<br />revert, and guided import<br />commands</div><div style='font-size: 70%'></div>" .->14
    14-. "<div>Dispatches exact reviewed<br />revisions and projects the<br />resulting batch state</div><div style='font-size: 70%'></div>" .->15
    14-. "<div>Shares scoped mode updates<br />and wait pointer state with<br />the active presentation</div><div style='font-size: 70%'></div>" .->10
    15-. "<div>Previews maintenance and<br />confirms the same displayed<br />plan</div><div style='font-size: 70%'></div>" .->25
    25-. "<div>Reads effects and sends<br />confirmations when the batch<br />is off</div><div style='font-size: 70%'></div>" .->35
    25-. "<div>Stages the reviewed effect<br />locally when the batch is on</div><div style='font-size: 70%'></div>" .->24
    24-. "<div>Stores scoped entries,<br />approval, and replay receipts<br />atomically</div><div style='font-size: 70%'></div>" .->44
    24-. "<div>Submits or withdraws an exact<br />approval and retries<br />transfers and receipts after<br />interruption</div><div style='font-size: 70%'></div>" .->47
    23-. "<div>Routes named saves through<br />the current mode and retains<br />the reviewed order of entries</div><div style='font-size: 70%'></div>" .->24
    35-. "<div>Routes track tag edits and<br />import copies through the<br />current mode</div><div style='font-size: 70%'></div>" .->24
    24-. "<div>Verifies pending copies,<br />retains reviewed hashes, and<br />releases retired data</div><div style='font-size: 70%'></div>" .->26
    23-. "<div>Hands off saved playlist<br />changes for replication</div><div style='font-size: 70%'></div>" .->37
    23-. "<div>Reads the current queue<br />snapshot for Save as playlist</div><div style='font-size: 70%'></div>" .->27
    15-. "<div>Executes lifecycle, transport<br />and mixer commands</div><div style='font-size: 70%'></div>" .->27
    27-. "<div>Restores the exact queue<br />entry and position, and saves<br />the checkpoint with the<br />confirmed play</div><div style='font-size: 70%'></div>" .->44
    27-. "<div>Loads the selected playlist<br />edition and routes queue<br />auto-save to the same catalog<br />owner</div><div style='font-size: 70%'></div>" .->23
    27-. "<div>Reads the local restart<br />opt-in and the effective<br />automatic fade duration</div><div style='font-size: 70%'></div>" .->17
    27-. "<div>Stages queue auto-save with<br />the playback checkpoint and<br />pauses background playlist<br />replay in batch mode</div><div style='font-size: 70%'></div>" .->24
    15-. "<div>Submits host commands or<br />requests current job state</div><div style='font-size: 70%'></div>" .->35
    35-. "<div>Uploads copies, submits typed<br />commands, and reads job<br />status</div><div style='font-size: 70%'>[HTTPS JSON and streamed files]</div>" .->47
    36-. "<div>Long polls authenticated<br />Android arrival frames</div><div style='font-size: 70%'></div>" .->35
    36-. "<div>Applies a fresh Android<br />arrival, selects Normal Sync,<br />and reads the selected peer</div><div style='font-size: 70%'></div>" .->15
    15-. "<div>Publishes typed outcomes</div><div style='font-size: 70%'></div>" .->11
    11-. "<div>Schedules immutable UI update</div><div style='font-size: 70%'></div>" .->10
    10-. "<div>Applies state on UIThread</div><div style='font-size: 70%'></div>" .->9
    17-. "<div>Reads local and last-known<br />shared preferences and clears<br />approved overrides in one<br />revision-checked transaction</div><div style='font-size: 70%'></div>" .->44
    15-. "<div>Reads, edits and resolves<br />contextual gestures or<br />requests system playback keys</div><div style='font-size: 70%'></div>" .->18
    18-. "<div>Reads and replaces the<br />device-local override set at<br />its expected revision</div><div style='font-size: 70%'></div>" .->44
    18-. "<div>Applies the opt-in key set<br />and keeps prior registrations<br />when an attempted replacement<br />is denied</div><div style='font-size: 70%'></div>" .->19
    19-. "<div>Registers, receives, and<br />releases owned playback key<br />gestures</div><div style='font-size: 70%'>[User32]</div>" .->6
    19-. "<div>An accepted activation<br />dispatches a bounded typed<br />playback transport request</div><div style='font-size: 70%'></div>" .->15
    18-. "<div>Creates a candidate session<br />and retains the prior<br />registration on denial</div><div style='font-size: 70%'></div>" .->20
    20-. "<div>Requests opt-in<br />GlobalShortcuts and receives<br />session-scoped activations</div><div style='font-size: 70%'>[D-Bus]</div>" .->6
    20-. "<div>Routes accepted activations<br />and refreshes the editor when<br />the portal changes or revokes<br />keys</div><div style='font-size: 70%'></div>" .->15
    17-. "<div>Configures log levels and<br />sinks</div><div style='font-size: 70%'></div>" .->45
    15-. "<div>Logs outcomes within<br />correlation scopes</div><div style='font-size: 70%'></div>" .->45
    45-. "<div>Opens the effective logs<br />directory in the system file<br />manager</div><div style='font-size: 70%'></div>" .->6
    27-. "<div>Reads the deck clock,<br />prepares the incoming deck,<br />and applies transport, blend,<br />gain, and EQ</div><div style='font-size: 70%'></div>" .->28
    27-. "<div>Activates a reviewed CLI<br />profile without starting<br />audio and invokes its mapped<br />transport</div><div style='font-size: 70%'></div>" .->29
    27-. "<div>Reads the exact profile<br />revision for engine proposal<br />and confirmation</div><div style='font-size: 70%'></div>" .->30
    28-. "<div>Outputs mixed audio</div><div style='font-size: 70%'></div>" .->6
    29-. "<div>Runs direct argv or<br />correlated newline-delimited<br />JSON with a deadline and<br />worker cleanup</div><div style='font-size: 70%'></div>" .->75
    30-. "<div>Reads and atomically writes<br />local YAML beside the desktop<br />settings</div><div style='font-size: 70%'></div>" .->6
    15-. "<div>Selects and queries the<br />session visualization</div><div style='font-size: 70%'></div>" .->34
    34-. "<div>Reads backend capability and<br />current deck context without<br />holding the transport lane</div><div style='font-size: 70%'></div>" .->27
    34-. "<div>Reads the latest bounded<br />mixed audio window</div><div style='font-size: 70%'></div>" .->28
    34-. "<div>Resolves the selected worker<br />activation and observes<br />detach</div><div style='font-size: 70%'></div>" .->31
    34-. "<div>Sends fresh telemetry and<br />validates correlated bounded<br />levels</div><div style='font-size: 70%'></div>" .->33
    34-. "<div>Publishes visualization and<br />detach state separately from<br />playback</div><div style='font-size: 70%'></div>" .->11
    15-. "<div>Installs, reviews trust,<br />enables, disables, and<br />removes an exact local<br />package version</div><div style='font-size: 70%'></div>" .->31
    16-. "<div>Starts worker supervision<br />after workspace activation<br />and joins it before closing<br />the store. Recovery mode<br />suppresses launches.</div><div style='font-size: 70%'></div>" .->31
    31-. "<div>Validates the captured local<br />selection before creating a<br />version</div><div style='font-size: 70%'></div>" .->32
    31-. "<div>Persists version-scoped trust<br />and enablement in a local<br />LiteDB transaction</div><div style='font-size: 70%'></div>" .->44
    31-. "<div>Publishes negotiated<br />contributions and panel<br />activation identity, and<br />detaches them when the worker<br />retires</div><div style='font-size: 70%'></div>" .->11
    31-. "<div>Records worker failures with<br />the plugin ID and version</div><div style='font-size: 70%'></div>" .->45
    32-. "<div>Copies selected archives to<br />private digest-addressed<br />storage</div><div style='font-size: 70%'></div>" .->6
    31-. "<div>Starts the exact locally<br />trusted and enabled version</div><div style='font-size: 70%'></div>" .->33
    33-. "<div>Rechecks the admitted digest<br />and opens an isolated working<br />copy</div><div style='font-size: 70%'></div>" .->32
    33-. "<div>Launches a child and<br />negotiates bounded<br />newline-delimited JSON</div><div style='font-size: 70%'></div>" .->74
    31-. "<div>Reads host-owned playback<br />context for panels and<br />submits a typed host command<br />when a live worker reply<br />matches the installed grant</div><div style='font-size: 70%'></div>" .->15
    31-. "<div>Forwards worker diagnostics</div><div style='font-size: 70%'></div>" .->45
    15-. "<div>Starts record operations</div><div style='font-size: 70%'></div>" .->37
    37-. "<div>Commits incremental pages or<br />the complete staged<br />replacement with its<br />checkpoint</div><div style='font-size: 70%'></div>" .->44
    15-. "<div>Stages favorite edits or<br />plays and resolves local<br />listening conflicts</div><div style='font-size: 70%'></div>" .->38
    38-. "<div>Stores chronological<br />operations, predecessor<br />revisions, and conflict<br />decisions</div><div style='font-size: 70%'></div>" .->44
    37-. "<div>Replays original operations<br />when reconnecting</div><div style='font-size: 70%'></div>" .->38
    37-. "<div>Resumes pending named saves<br />after verifying the<br />registered host feed</div><div style='font-size: 70%'></div>" .->23
    37-. "<div>Resumes pending queue<br />auto-saves after verifying<br />the registered host feed and<br />leaves transport available<br />during publication</div><div style='font-size: 70%'></div>" .->27
    38-. "<div>Publishes the exact scoped<br />listening intent and reads<br />its receipt</div><div style='font-size: 70%'></div>" .->47
    37-. "<div>Enrolls a provisioned<br />identity, reads the registry,<br />and pulls and acknowledges<br />library changes</div><div style='font-size: 70%'></div>" .->47
    47-. "<div>Forwards active Android peer<br />state</div><div style='font-size: 70%'></div>" .->37
    37-. "<div>Reports sync and peer events</div><div style='font-size: 70%'></div>" .->15
    47-. "<div>Reads configured credentials<br />and the TLS certificate from<br />local OS stores</div><div style='font-size: 70%'></div>" .->6
    9-. "<div>Submits typed intent</div><div style='font-size: 70%'></div>" .->15
    15-. "<div>Validates and applies desktop<br />bootstrap actions</div><div style='font-size: 70%'></div>" .->16
    16-. "<div>Initializes playback,<br />advances it from the native<br />clock, and checkpoints the<br />stable session on shutdown</div><div style='font-size: 70%'></div>" .->15
    16-. "<div>Resolves effective paths and<br />startup configuration</div><div style='font-size: 70%'></div>" .->17
    16-. "<div>Records correlated settings<br />and cache milestones and<br />exposes redacted in-memory<br />repair diagnostics</div><div style='font-size: 70%'></div>" .->45
    16-. "<div>Opens the validated desktop<br />store</div><div style='font-size: 70%'></div>" .->44

  end
```

## HostComponents

```mermaid
graph LR
  linkStyle default fill:#ffffff

  subgraph diagram ["Component View: Beets Man - Library host"]
    style diagram fill:#ffffff,stroke:#ffffff

    2["<div style='font-weight: bold'>beets</div><div style='font-size: 70%; margin-top: 0px'>[Software System]</div><div style='font-size: 80%; margin-top:10px'>Owns music tagging,<br />organization, and the source<br />catalog.</div>"]
    style 2 fill:#ffffff,stroke:#444444,color:#444444
    3["<div style='font-weight: bold'>MusicBrainz</div><div style='font-size: 70%; margin-top: 0px'>[Software System]</div><div style='font-size: 80%; margin-top:10px'>Supplies candidate release<br />identities and metadata for<br />guided import.</div>"]
    style 3 fill:#ffffff,stroke:#444444,color:#444444
    4["<div style='font-weight: bold'>Syncthing</div><div style='font-size: 70%; margin-top: 0px'>[Software System]</div><div style='font-size: 80%; margin-top:10px'>Moves media files between the<br />host and registered replicas.</div>"]
    style 4 fill:#ffffff,stroke:#444444,color:#444444
    6["<div style='font-weight: bold'>Operating system</div><div style='font-size: 70%; margin-top: 0px'>[Software System]</div><div style='font-size: 80%; margin-top:10px'>Provides local credentials,<br />certificates, preferences<br />paths, windows, hotkeys, and<br />audio output.</div>"]
    style 6 fill:#ffffff,stroke:#444444,color:#444444

    subgraph 7 ["Beets Man"]
      style 7 fill:#ffffff,stroke:#444444,color:#444444

      subgraph 47 ["Library host"]
        style 47 fill:#ffffff,stroke:#444444,color:#444444

        48["<div style='font-weight: bold'>Library host startup</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Loads reference-only<br />configuration, validates<br />local store and export paths,<br />and starts one HTTPS listener<br />with authenticated routes and<br />durable transfer workers.</div>"]
        style 48 fill:#ffffff,stroke:#444444,color:#444444
        49["<div style='font-weight: bold'>Versioned host API</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Authenticates registered<br />devices and dispatches host<br />work.</div>"]
        style 49 fill:#ffffff,stroke:#444444,color:#444444
        50["<div style='font-weight: bold'>Import staging</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Reserves an ordered manifest<br />for a registered desktop.<br />Validates each private copy<br />and accepts a durable import<br />job only after every file<br />matches the manifest.</div>"]
        style 50 fill:#ffffff,stroke:#444444,color:#444444
        51["<div style='font-weight: bold'>beets job coordinator</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Journals, executes, and<br />reconciles external library<br />writes.</div>"]
        style 51 fill:#ffffff,stroke:#444444,color:#444444
        52["<div style='font-weight: bold'>Native library setup and configuration</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Reports the provisioned<br />library, initializes its<br />catalog and YAML, and commits<br />the Operator's approved<br />naming, import behavior, and<br />native plugin edits.</div>"]
        style 52 fill:#ffffff,stroke:#444444,color:#444444
        53["<div style='font-weight: bold'>Track tag edits</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Reads revisioned track tags,<br />admits one patch and receipt,<br />and verifies the native tag<br />write before publishing a<br />catalog revision.</div>"]
        style 53 fill:#ffffff,stroke:#444444,color:#444444
        54["<div style='font-weight: bold'>Library maintenance previews</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Uses the selected catalog<br />revision to preview<br />organization or removal.<br />Records a scoped plan and<br />admits one exact mode and<br />operation.</div>"]
        style 54 fill:#ffffff,stroke:#444444,color:#444444
        55["<div style='font-weight: bold'>Approved library batch service</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Journals the exact approved<br />review and publishes<br />catalog-only batches. Records<br />pre-write withdrawal so a<br />delayed approval cannot<br />start.</div>"]
        style 55 fill:#ffffff,stroke:#444444,color:#444444
        56["<div style='font-weight: bold'>Track rating publication</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Updates the nullable catalog<br />rating and publishes its<br />revision with the exact<br />operation receipt and peer<br />deliveries.</div>"]
        style 56 fill:#ffffff,stroke:#444444,color:#444444
        57["<div style='font-weight: bold'>Approved native batch worker</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Preflights and reconciles<br />organization, tag edits,<br />approved removals, and<br />decided imports on the shared<br />beets lane. Publishes<br />verified effects together.</div>"]
        style 57 fill:#ffffff,stroke:#444444,color:#444444
        58["<div style='font-weight: bold'>Approved batch import staging</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Receives and verifies the<br />missing copies declared in<br />the approved review. Stores<br />them privately by approval,<br />entry and ordinal.</div>"]
        style 58 fill:#ffffff,stroke:#444444,color:#444444
        59["<div style='font-weight: bold'>Approved batch import review</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Offers guided choices for<br />verified private albums and<br />records each originating<br />desktop decision against its<br />exact review revision.</div>"]
        style 59 fill:#ffffff,stroke:#444444,color:#444444
        60["<div style='font-weight: bold'>Library removal worker</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Removes approved catalog<br />records by exact native<br />identity and path. Deletes<br />pinned audio only after a<br />separate explicit<br />authorization. Reconciles<br />both effects before advancing<br />the catalog feed.</div>"]
        style 60 fill:#ffffff,stroke:#444444,color:#444444
        61["<div style='font-weight: bold'>Organization worker</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Checks approved source and<br />destination paths, copies the<br />exact audio bytes while<br />retaining the source, and<br />reconciles the native record<br />before publishing.</div>"]
        style 61 fill:#ffffff,stroke:#444444,color:#444444
        62["<div style='font-weight: bold'>Album match preview</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Searches release metadata,<br />runs the native matcher in<br />disposable catalogs, and<br />compares suggested titles in<br />staged source order.</div>"]
        style 62 fill:#ffffff,stroke:#444444,color:#444444
        63["<div style='font-weight: bold'>Catalog and revision feed</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Publishes verified catalog<br />and shared user records in<br />consistent change pages and<br />snapshots.</div>"]
        style 63 fill:#ffffff,stroke:#444444,color:#444444
        64["<div style='font-weight: bold'>Catalog replication routes</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Reads a fixed upper revision,<br />captures recipient-scoped<br />snapshots, and serves<br />notification pulls and<br />acknowledgements over<br />authenticated HTTPS.</div>"]
        style 64 fill:#ffffff,stroke:#444444,color:#444444
        65["<div style='font-weight: bold'>Library record publication</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Validates eligible defaults,<br />checks favorite revisions,<br />and merges listening history<br />by play ID.</div>"]
        style 65 fill:#ffffff,stroke:#444444,color:#444444
        66["<div style='font-weight: bold'>Desktop registration</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Enrolls the provisioned<br />desktop and returns the<br />roster with host activity<br />observations. Active<br />Operators can revoke another<br />desktop at its reviewed<br />registry revision.</div>"]
        style 66 fill:#ffffff,stroke:#444444,color:#444444
        67["<div style='font-weight: bold'>Notification queue</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Persists committed changes<br />and tracks acknowledged<br />recipients.</div>"]
        style 67 fill:#ffffff,stroke:#444444,color:#444444
        68["<div style='font-weight: bold'>Device export manager</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Uses bundled and validated<br />local YAML player profiles.<br />Stages ordered playlist bytes<br />in the selected format and<br />adds only missing audio.<br />Commits profile changes after<br />verified file effects.</div>"]
        style 68 fill:#ffffff,stroke:#444444,color:#444444
        69["<div style='font-weight: bold'>Media directory and pairing</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Reads the configured<br />destination of an active<br />native device for review.<br />Scopes approval to the<br />registered peer and commits<br />the original response and<br />Android profile. Refreshes<br />receiver acceptance from the<br />approved folder.</div>"]
        style 69 fill:#ffffff,stroke:#444444,color:#444444
        70["<div style='font-weight: bold'>Syncthing adapter</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Offers the approved send-only<br />folder. Verifies Android<br />receiver acceptance and scope<br />before and after index reads.<br />Reads PC mirror progress,<br />applies scoped controls, and<br />forwards live peer<br />transitions.</div>"]
        style 70 fill:#ffffff,stroke:#444444,color:#444444
        71["<div style='font-weight: bold'>Android arrival relay</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Publishes current registered<br />Android connections with live<br />arrival revisions. Reconciles<br />native restart or gaps<br />without replaying historical<br />arrivals.</div>"]
        style 71 fill:#ffffff,stroke:#444444,color:#444444
        72["<div style='font-weight: bold'>Host repositories</div><div style='font-size: 70%; margin-top: 0px'>[Component: LiteDB adapter]</div><div style='font-size: 80%; margin-top:10px'>Maps authoritative documents,<br />operation receipts, revisions<br />and delivery records to host<br />LiteDB collections. Runs<br />atomic host writes.</div>"]
        style 72 fill:#ffffff,stroke:#444444,color:#444444
      end

      73["<div style='font-weight: bold'>Host state</div><div style='font-size: 70%; margin-top: 0px'>[Container: LiteDB]</div><div style='font-size: 80%; margin-top:10px'>Registrations, beets job<br />journal, catalog, shared<br />preferences, and notification<br />delivery.</div>"]
      style 73 fill:#ffffff,stroke:#444444,color:#444444
      8["<div style='font-weight: bold'>Desktop app</div><div style='font-size: 70%; margin-top: 0px'>[Container: Avalonia 12 and .NET 10]</div><div style='font-size: 80%; margin-top:10px'>Local browsing, playback,<br />configuration, and user<br />actions.</div>"]
      style 8 fill:#ffffff,stroke:#444444,color:#444444
    end

    8-. "<div>Submits or withdraws an exact<br />approval and retries<br />transfers and receipts after<br />interruption</div><div style='font-size: 70%'></div>" .->49
    49-. "<div>Forwards active Android peer<br />state</div><div style='font-size: 70%'></div>" .->8
    48-. "<div>Registers the authenticated<br />host routes</div><div style='font-size: 70%'></div>" .->49
    48-. "<div>Reads scoped credentials and<br />the TLS certificate</div><div style='font-size: 70%'></div>" .->6
    48-. "<div>Opens and owns the configured<br />LiteDB store</div><div style='font-size: 70%'></div>" .->72
    48-. "<div>Starts the configured native<br />import worker</div><div style='font-size: 70%'></div>" .->51
    48-. "<div>Binds the registered share<br />roots and workers</div><div style='font-size: 70%'></div>" .->68
    49-. "<div>Dispatches beets jobs</div><div style='font-size: 70%'></div>" .->51
    49-. "<div>Accepts listening and default<br />changes from an authenticated<br />registered desktop</div><div style='font-size: 70%'></div>" .->65
    49-. "<div>Dispatches authenticated<br />roster, enrollment and<br />revocation requests</div><div style='font-size: 70%'></div>" .->66
    49-. "<div>Records coalesced activity<br />for authenticated<br />same-library desktops</div><div style='font-size: 70%'></div>" .->72
    66-. "<div>Commits the registration<br />state, registry revision and<br />exact operation receipt</div><div style='font-size: 70%'></div>" .->72
    65-. "<div>Commits the record or<br />tombstone with its exact<br />operation receipt</div><div style='font-size: 70%'></div>" .->72
    65-. "<div>Publishes favorites, distinct<br />plays and eligible defaults<br />to registered peers</div><div style='font-size: 70%'></div>" .->63
    49-. "<div>Reads registered instance<br />state and authorized Android<br />bindings</div><div style='font-size: 70%'></div>" .->72
    72-. "<div>Queries collections and<br />commits host transactions</div><div style='font-size: 70%'></div>" .->73
    49-. "<div>Authenticates and accepts<br />uploaded album copies</div><div style='font-size: 70%'></div>" .->50
    49-. "<div>Reads track tags and admits<br />revision-pinned edits</div><div style='font-size: 70%'></div>" .->53
    53-. "<div>Reads scoped catalog records<br />and commits the patch,<br />baseline, job and receipt</div><div style='font-size: 70%'></div>" .->72
    53-. "<div>Applies one item-level edit<br />in place and independently<br />reads its catalog and<br />embedded tags</div><div style='font-size: 70%'></div>" .->2
    53-. "<div>Commits the verified edit and<br />its originating operation as<br />one revision</div><div style='font-size: 70%'></div>" .->63
    49-. "<div>Dispatches an authenticated<br />revision-pinned rating change</div><div style='font-size: 70%'></div>" .->56
    56-. "<div>Commits the track rating,<br />feed revision, receipt and<br />deliveries atomically</div><div style='font-size: 70%'></div>" .->72
    49-. "<div>Previews and confirms<br />organization or the selected<br />removal mode</div><div style='font-size: 70%'></div>" .->54
    49-. "<div>Submits, withdraws or reads<br />the originating desktop's<br />approved batch</div><div style='font-size: 70%'></div>" .->55
    49-. "<div>Streams copies for exact<br />approved import file<br />identities</div><div style='font-size: 70%'></div>" .->58
    55-. "<div>Reserves operation IDs and<br />serializes withdrawal, native<br />start and publication</div><div style='font-size: 70%'></div>" .->72
    58-. "<div>Reads the approved manifest<br />and records receipts after<br />byte verification</div><div style='font-size: 70%'></div>" .->72
    49-. "<div>Records Keep tags, Use match,<br />or Skip for the exact<br />approved entry</div><div style='font-size: 70%'></div>" .->59
    51-. "<div>Discovers choices for entries<br />whose private uploads have<br />finished</div><div style='font-size: 70%'></div>" .->59
    59-. "<div>Uses the guided matcher with<br />the private batch staging<br />namespace</div><div style='font-size: 70%'></div>" .->62
    59-. "<div>Persists the public review,<br />private match identities and<br />original decision receipts</div><div style='font-size: 70%'></div>" .->72
    55-. "<div>Publishes all playlist<br />effects from an approved<br />playlist-only batch together</div><div style='font-size: 70%'></div>" .->63
    51-. "<div>Resumes the approved batch<br />before starting other native<br />work</div><div style='font-size: 70%'></div>" .->57
    57-. "<div>Checks all import decisions,<br />pins targets and playlists,<br />and stores durable file, tag<br />and import evidence</div><div style='font-size: 70%'></div>" .->72
    57-. "<div>Prepares matched copies in<br />private and reconciles exact<br />import, edit, organization<br />and removal effects</div><div style='font-size: 70%'></div>" .->2
    57-. "<div>Publishes all verified<br />changes as one revision and<br />settles skip-only batches at<br />the existing head</div><div style='font-size: 70%'></div>" .->63
    54-. "<div>Previews exact organization<br />destinations and fingerprints<br />the selected audio files</div><div style='font-size: 70%'></div>" .->2
    54-. "<div>Pins the plan and admits the<br />approval as one durable job<br />and receipt</div><div style='font-size: 70%'></div>" .->72
    51-. "<div>Drains catalog and explicitly<br />approved audio removals on<br />the shared beets lane</div><div style='font-size: 70%'></div>" .->60
    60-. "<div>Fences the native attempt and<br />commits track tombstones, the<br />job status and peer<br />deliveries</div><div style='font-size: 70%'></div>" .->72
    60-. "<div>Removes matching catalog<br />records, checks surviving<br />native references, and<br />verifies the exact approved<br />file effect</div><div style='font-size: 70%'></div>" .->2
    60-. "<div>Publishes the verified<br />deletion as one revision</div><div style='font-size: 70%'></div>" .->63
    51-. "<div>Executes and recovers<br />approved organization on the<br />shared beets lane</div><div style='font-size: 70%'></div>" .->61
    61-. "<div>Persists the source digest<br />and approved path mapping<br />before writing, then commits<br />verified paths</div><div style='font-size: 70%'></div>" .->72
    61-. "<div>Updates only the pinned<br />item's path after copying and<br />verifying its media</div><div style='font-size: 70%'></div>" .->2
    61-. "<div>Publishes the verified track<br />paths together in one<br />revision</div><div style='font-size: 70%'></div>" .->63
    50-. "<div>Stores manifests, accepts a<br />job once per upload, and<br />returns original receipts</div><div style='font-size: 70%'></div>" .->72
    51-. "<div>Consumes a completed staged<br />upload by ID</div><div style='font-size: 70%'></div>" .->50
    51-. "<div>Obtains release comparisons<br />when matching is enabled</div><div style='font-size: 70%'></div>" .->62
    62-. "<div>Reads verified staged source<br />paths</div><div style='font-size: 70%'></div>" .->50
    62-. "<div>Previews exact releases in<br />disposable catalogs</div><div style='font-size: 70%'></div>" .->2
    62-. "<div>Searches using album and<br />album-artist tags</div><div style='font-size: 70%'>[HTTPS JSON]</div>" .->3
    51-. "<div>Persists job intent and<br />outcome</div><div style='font-size: 70%'></div>" .->72
    49-. "<div>Reads the provisioned library<br />and dispatches versioned<br />initialization and<br />configuration</div><div style='font-size: 70%'></div>" .->52
    52-. "<div>Commits setup checkpoints,<br />effective native options, and<br />exact write receipts</div><div style='font-size: 70%'></div>" .->72
    52-. "<div>Creates a private native<br />catalog and verifies selected<br />local plugins</div><div style='font-size: 70%'></div>" .->2
    51-. "<div>Loads the committed native<br />settings revision for a new<br />command</div><div style='font-size: 70%'></div>" .->72
    51-. "<div>Executes or reconciles an<br />operation</div><div style='font-size: 70%'></div>" .->2
    51-. "<div>Publishes reconciled state</div><div style='font-size: 70%'></div>" .->63
    49-. "<div>Queries revision pages and<br />snapshots</div><div style='font-size: 70%'></div>" .->63
    49-. "<div>Dispatches catalog change and<br />notification requests</div><div style='font-size: 70%'></div>" .->64
    64-. "<div>Reads contiguous revisions,<br />captures the scoped catalog,<br />and updates recipient<br />deliveries</div><div style='font-size: 70%'></div>" .->72
    63-. "<div>Commits authoritative<br />records, revisions and<br />delivery records together</div><div style='font-size: 70%'></div>" .->72
    63-. "<div>Enqueues correlated<br />publication</div><div style='font-size: 70%'></div>" .->67
    67-. "<div>Stores recipient progress</div><div style='font-size: 70%'></div>" .->72
    49-. "<div>Pulls and acknowledges queued<br />notifications</div><div style='font-size: 70%'></div>" .->67
    49-. "<div>Edits staged plans, prepares<br />and publishes reviewed plans,<br />and reads or retries<br />transfers</div><div style='font-size: 70%'></div>" .->68
    49-. "<div>Reads registered media state<br />and pairing candidates and<br />dispatches pairing and mirror<br />commands</div><div style='font-size: 70%'></div>" .->69
    69-. "<div>Offers the folder, verifies<br />receiver acceptance and<br />mirror progress, and applies<br />scoped controls</div><div style='font-size: 70%'></div>" .->70
    69-. "<div>Reserves approvals and stores<br />bindings, observations and<br />operation receipts</div><div style='font-size: 70%'></div>" .->72
    68-. "<div>Reads ordered playlist<br />entries and source track<br />identities</div><div style='font-size: 70%'></div>" .->63
    68-. "<div>Commits prepared preview<br />identity, operation receipts,<br />progress and export ownership</div><div style='font-size: 70%'></div>" .->72
    68-. "<div>Reads receiver inventory and<br />dispatches durable scans for<br />committed sender folders</div><div style='font-size: 70%'></div>" .->70
    70-. "<div>Offers scoped folders,<br />controls PC mirrors and<br />observes connections</div><div style='font-size: 70%'></div>" .->4
    70-. "<div>Publishes confirmed<br />connections from the<br />continuous native event<br />stream</div><div style='font-size: 70%'></div>" .->71
    49-. "<div>Waits for authenticated<br />Android connection<br />observations</div><div style='font-size: 70%'></div>" .->71
    8-. "<div>Uses playback, hotkeys, and<br />credential services</div><div style='font-size: 70%'></div>" .->6
    8-. "<div>Discovers nearby instances<br />and exchanges mutually<br />approved records and audio<br />directly</div><div style='font-size: 70%'>[DNS-SD and authenticated TLS]</div>" .->8

  end
```

## DesktopLiteDbEntities

```mermaid
graph LR
  linkStyle default fill:#ffffff

  subgraph diagram ["Desktop state LiteDB entities"]
    style diagram fill:#ffffff,stroke:#ffffff

    297["<div style='font-weight: bold'>Desktop / catalog_artists</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: ArtistId (Guid).<br />LibraryId: Guid.<br />SourceRevision: Int64. Name<br />and SortName: string.</div>"]
    style 297 fill:#ffffff,stroke:#444444,color:#444444
    298["<div style='font-weight: bold'>Desktop / catalog_albums</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: AlbumId (Guid).<br />LibraryId: Guid.<br />AlbumArtistId: Guid?.<br />SourceRevision: Int64. Title<br />and SortTitle: string.</div>"]
    style 298 fill:#ffffff,stroke:#444444,color:#444444
    299["<div style='font-weight: bold'>Desktop / catalog_tracks</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: TrackId (Guid).<br />LibraryId: Guid. ArtistId and<br />AlbumId: Guid?.<br />SourceRevision: Int64. Title,<br />SortTitle, RelativePath and<br />Genre: string?. TrackNumber,<br />DiscNumber, Year, and Rating:<br />Int32?. DurationTicks:<br />Int64?. TagAlbum and<br />TagAlbumArtist: optional<br />string overrides. An omitted<br />override inherits the album<br />value and an explicit null<br />clears it.</div>"]
    style 299 fill:#ffffff,stroke:#444444,color:#444444
    300["<div style='font-weight: bold'>Desktop / catalog_playlists</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: PlaylistId (Guid).<br />LibraryId: Guid.<br />SourceRevision and<br />PlaylistRevision: Int64.<br />Name: string. Entries:<br />ordered { EntryId: Guid,<br />TrackId: Guid } list.</div>"]
    style 300 fill:#ffffff,stroke:#444444,color:#444444
    301["<div style='font-weight: bold'>Desktop / listening_records</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: stable PlayId or derived<br />library and track Guid for<br />favorites. LibraryId,<br />ListenerId and TrackId: Guid.<br />The shared profile is the<br />library ID. Kind: Play or<br />Favorite. SourceRevision:<br />Int64. PlayedAtUtcTicks:<br />Int64 for plays. Deleted:<br />Boolean on retained<br />tombstones.</div>"]
    style 301 fill:#ffffff,stroke:#444444,color:#444444
    302["<div style='font-weight: bold'>Desktop / shared_preference_cache</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: Guid derived from<br />library and preference key.<br />LibraryId: Guid. Kind:<br />SharedDefault. PreferenceKey:<br />string. RegistryVersion:<br />Int32. SourceRevision: Int64.<br />Live records contain exactly<br />one of DurationTicks: Int64,<br />Flag: Boolean, or Text:<br />string. Deleted: Boolean on<br />retained tombstones.</div>"]
    style 302 fill:#ffffff,stroke:#444444,color:#444444
    303["<div style='font-weight: bold'>Desktop / playlist_drafts</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: DraftId (Guid) for a<br />private draft or<br />direct/AgreementId/DraftId<br />for a shared draft.<br />PlaylistId: Guid?.<br />ExpectedHostRevision: Int64?.<br />DraftRevision: Int64.<br />ProposedName: string.<br />Entries: ordered { EntryId:<br />Guid, TrackId: Guid } list.</div>"]
    style 303 fill:#ffffff,stroke:#444444,color:#444444
    304["<div style='font-weight: bold'>Desktop / playback_sessions</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: SessionId (Guid).<br />CheckpointRevision,<br />QueueRevision and<br />PositionTicks: Int64.<br />ActiveEntryId: Guid?.<br />WasPlaying: Boolean, absent<br />on older checkpoints and then<br />read as false. ActivePlay:<br />optional {PlayId, TrackId,<br />QueueEntryId} for the open<br />primary occurrence. Shuffle:<br />Boolean. Repeat: string enum.<br />Queue: ordered { EntryId:<br />Guid, TrackId: Guid } list.<br />PlaylistBacking: optional {<br />PlaylistId: Guid, Revision:<br />Int64, Name: string,<br />DirectCatalog: optional<br />{AgreementId: Guid,<br />LocalCatalogId: Guid},<br />LastSave: direct operation<br />key?, StagedSave: optional {<br />OperationId and BatchId:<br />Guid, Revision: Int64,<br />Position: Int32 } }.</div>"]
    style 304 fill:#ffffff,stroke:#444444,color:#444444
    305["<div style='font-weight: bold'>Desktop / preference_overrides</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: PreferenceKey (string).<br />RegistryVersion: Int32.<br />LocalRevision: Int64. Value:<br />typed preference. The<br />playback restart toggle is<br />Boolean and local only.<br />Automatic fade duration uses<br />Int64 ticks. Appearance theme<br />and desktop-local whitespace<br />use canonical text. The<br />direct-peer.discoveryEnabled<br />Boolean has its own<br />compare-and-set revision.<br />Null retains the local<br />revision after an override is<br />cleared.</div>"]
    style 305 fill:#ffffff,stroke:#444444,color:#444444
    306["<div style='font-weight: bold'>Desktop / shortcut_bindings</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: singleton 'local'.<br />RegistryVersion: Int32.<br />Revision: Int64. Overrides: {<br />ActionId, Scope, Gesture }<br />entries keyed by scope and<br />action with canonical gesture<br />values. Actual OS<br />registrations use a separate<br />runtime revision.</div>"]
    style 306 fill:#ffffff,stroke:#444444,color:#444444
    307["<div style='font-weight: bold'>Desktop / plugin_registry</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: singleton 'local'.<br />Revision: Int64. Versions:<br />entries keyed by PluginId and<br />Version with MinimumProtocol<br />and MaximumProtocol: Int32,<br />EntryPoint and ArchiveSha256:<br />string, Trust: enum, Enabled:<br />Boolean, and Contributions {<br />Id, Kind, HostAction?:<br />string, Panel?: { Title,<br />ActionId, Fields [{ Id,<br />Label, Kind, Required,<br />MaximumLength }] } }. Local<br />only.</div>"]
    style 307 fill:#ffffff,stroke:#444444,color:#444444
    308["<div style='font-weight: bold'>Desktop / pending_operations</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: (OriginInstanceId,<br />OperationId), both Guid. A<br />shared playlist save prefixes<br />that key with<br />direct/AgreementId and stores<br />a nullable Guid<br />DirectAgreementId.<br />CommandType and State:<br />string. State index supports<br />pending named saves.<br />SavePlaylist adds DraftId and<br />QueueSessionId: Guid?,<br />ExpectedRevision: Int64?, and<br />BSON Payload with Version:<br />Int32, DraftRevision: Int64,<br />PlaylistId: Guid?, Name:<br />string, Entries: ordered<br />EntryId and TrackId pairs,<br />CommittedPlaylistId: Guid?,<br />CommittedRevision,<br />CommittedDraftRevision and<br />CommittedFeedRevision:<br />Int64?. QueueSource<br />optionally holds<br />QueueRevision: Int64,<br />IntentHash: string,<br />Predecessor: operation key?,<br />and ExpectedRevisionPinned:<br />Boolean. ConflictCode:<br />string?, ActualHostRevision:<br />Int64?, and Issues: { Code:<br />string, Field: string? }<br />list. Listener operations use<br />LibraryId and RecordId: Guid,<br />Predecessor: Guid?, indexed<br />ListenerScope and<br />ListenerRecordKey: string,<br />Order and optional<br />ReceiptRevision: Int64,<br />optional RevisionPinned:<br />Boolean, immutable<br />OriginalPayload and pinned<br />Payload JSON. Named playlist<br />and listener conflict<br />resolutions use LibraryId,<br />optional JSON<br />ResolutionIntent and optional<br />Guid ResolutionOperationId.<br />Standalone ratings, shared<br />rating, metadata and listener<br />edits, and local batch<br />approval or withdrawal use<br />LibraryId and optional<br />RatingIntent and<br />RatingReceipt JSON strings.<br />Shared record receipts carry<br />the exact agreement and local<br />catalog selection in the<br />intent. A shared tag edit or<br />catalog-only removal stores<br />its published job and<br />resulting revision in<br />RatingReceipt.</div>"]
    style 308 fill:#ffffff,stroke:#444444,color:#444444
    309["<div style='font-weight: bold'>Desktop / library_batch_modes</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: (LibraryId,<br />OriginInstanceId). Both IDs:<br />Guid. Direct peer scopes<br />prefix their keys with<br />direct/ and use the<br />AgreementId as LibraryId.<br />Payload JSON: BatchId and<br />ReviewId: Guid?, Revision:<br />Int64, ChangeCount: Int32,<br />and optional Seal with the<br />approved Command and commit<br />OperationId.</div>"]
    style 309 fill:#ffffff,stroke:#444444,color:#444444
    310["<div style='font-weight: bold'>Desktop / library_batch_entries</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: (LibraryId,<br />OriginInstanceId, BatchId,<br />Position). BatchKey: scope<br />and BatchId. OperationId:<br />Guid. Position: Int32.<br />Payload JSON: typed tag,<br />rating, favorite, import,<br />organize, remove, or playlist<br />change in review order. A<br />rating carries TrackId,<br />expected track revision,<br />previous nullable rating and<br />proposed nullable rating. A<br />favorite carries TrackId,<br />expected record revision, and<br />previous and proposed Boolean<br />values. Maintenance retains<br />the plan ID, ordered track<br />IDs, catalog revision and<br />exact paths, with explicit<br />removal mode when applicable.</div>"]
    style 310 fill:#ffffff,stroke:#444444,color:#444444
    311["<div style='font-weight: bold'>Desktop / library_batch_receipts</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: (LibraryId,<br />OriginInstanceId,<br />OperationId). All IDs: Guid.<br />Kind: Stage, Commit, or<br />Direct. Stage Payload JSON<br />holds fingerprint, staged<br />receipt and optional<br />published queue source and<br />playlist version. Commit<br />Payload holds approved<br />command and original<br />publication receipt. Direct<br />Payload is serialized JSON<br />null.</div>"]
    style 311 fill:#ffffff,stroke:#444444,color:#444444
    312["<div style='font-weight: bold'>Desktop / library_batch_import_copies</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: (LibraryId,<br />OriginInstanceId,<br />OperationId). ScopeKey:<br />LibraryId and<br />OriginInstanceId.<br />OperationId: Guid. Owns a<br />private staged folder until<br />the corresponding import<br />entry is retired.</div>"]
    style 312 fill:#ffffff,stroke:#444444,color:#444444
    313["<div style='font-weight: bold'>Desktop / sync_checkpoints</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: (LibraryId, catalog) for<br />host replication; (LibraryId,<br />local-catalog) for standalone<br />indexing and publication;<br />(LibraryId, OriginInstanceId,<br />listener-outbox) for<br />operation order. LibraryId:<br />Guid. Feed: string on host<br />checkpoints. AppliedRevision<br />or LastOrder: Int64.<br />OriginInstanceId and<br />LastSnapshotId: Guid?.<br />SnapshotRequired: Boolean?.</div>"]
    style 313 fill:#ffffff,stroke:#444444,color:#444444
    314["<div style='font-weight: bold'>Desktop / catalog_snapshot_stages</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: (LibraryId, InstanceId).<br />SnapshotId: Guid.<br />UpperRevision and<br />ExpectedCursor: Int64.<br />TotalCount and ReceivedCount:<br />Int32.</div>"]
    style 314 fill:#ffffff,stroke:#444444,color:#444444
    315["<div style='font-weight: bold'>Desktop / catalog_snapshot_stage_rows</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: (LibraryId, InstanceId,<br />Offset). Owner: library and<br />instance key. Payload: source<br />revision and versioned<br />entity.</div>"]
    style 315 fill:#ffffff,stroke:#444444,color:#444444
    316["<div style='font-weight: bold'>Desktop / store_schema</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: singleton 'store'.<br />StoreId: Guid and stable<br />identity of the single<br />playback session in this<br />local store. StoreRole:<br />Desktop. SchemaVersion:<br />Int32.</div>"]
    style 316 fill:#ffffff,stroke:#444444,color:#444444

    298-. "<div>Optional AlbumArtistId</div><div style='font-size: 70%'></div>" .->297
    299-. "<div>Optional ArtistId</div><div style='font-size: 70%'></div>" .->297
    299-. "<div>Optional AlbumId</div><div style='font-size: 70%'></div>" .->298
    300-. "<div>Ordered entries by TrackId</div><div style='font-size: 70%'></div>" .->299
    301-. "<div>TrackId</div><div style='font-size: 70%'></div>" .->299
    303-. "<div>Optional target PlaylistId</div><div style='font-size: 70%'></div>" .->300
    303-. "<div>Ordered draft entries by<br />TrackId</div><div style='font-size: 70%'></div>" .->299
    304-. "<div>Ordered queue entries by<br />TrackId</div><div style='font-size: 70%'></div>" .->299
    304-. "<div>Commits an observed play and<br />its original operation with<br />the playback checkpoint</div><div style='font-size: 70%'></div>" .->308
    308-. "<div>Optional DraftId retained for<br />reconciliation</div><div style='font-size: 70%'></div>" .->303
    308-. "<div>Optional QueueSessionId for<br />ordered auto-save replay</div><div style='font-size: 70%'></div>" .->304
    304-. "<div>Reconciles staged auto-save<br />and published playlist<br />version by BatchId and<br />OperationId</div><div style='font-size: 70%'></div>" .->311
    313-. "<div>Commits with the applied<br />artist page</div><div style='font-size: 70%'></div>" .->297
    313-. "<div>Commits with the applied<br />album page</div><div style='font-size: 70%'></div>" .->298
    313-. "<div>Commits with the applied<br />track page</div><div style='font-size: 70%'></div>" .->299
    313-. "<div>Commits with the applied<br />playlist page</div><div style='font-size: 70%'></div>" .->300
    313-. "<div>Commits with the applied<br />listening records</div><div style='font-size: 70%'></div>" .->301
    308-. "<div>Allocates the listener<br />operation order in the<br />staging transaction</div><div style='font-size: 70%'></div>" .->313
    313-. "<div>Commits with the applied<br />shared defaults</div><div style='font-size: 70%'></div>" .->302
    315-. "<div>Owner and contiguous position<br />identify pending data</div><div style='font-size: 70%'></div>" .->314
    314-. "<div>LastSnapshotId and upper<br />revision commit with complete<br />catalog replacement</div><div style='font-size: 70%'></div>" .->313
    305-. "<div>Resolves the next preference<br />source by key</div><div style='font-size: 70%'></div>" .->302
    309-. "<div>BatchId and positions from 1<br />through ChangeCount</div><div style='font-size: 70%'></div>" .->310
    311-. "<div>Origin scope and batch<br />version</div><div style='font-size: 70%'></div>" .->309
    310-. "<div>OperationId identifies the<br />staged intent</div><div style='font-size: 70%'></div>" .->311
    312-. "<div>OperationId identifies the<br />active ordered import<br />manifest</div><div style='font-size: 70%'></div>" .->310

  end
```

## HostLiteDbEntities

```mermaid
graph LR
  linkStyle default fill:#ffffff

  subgraph diagram ["Host state LiteDB entities"]
    style diagram fill:#ffffff,stroke:#ffffff

    317["<div style='font-weight: bold'>Host / catalog_artists</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: ArtistId (Guid).<br />LibraryId: Guid. Revision:<br />Int64. Name and SortName:<br />string.</div>"]
    style 317 fill:#ffffff,stroke:#444444,color:#444444
    318["<div style='font-weight: bold'>Host / catalog_albums</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: AlbumId (Guid).<br />LibraryId: Guid.<br />AlbumArtistId: Guid?.<br />Revision: Int64.<br />BeetsAlbumId: Int64?. Title<br />and SortTitle: string.</div>"]
    style 318 fill:#ffffff,stroke:#444444,color:#444444
    319["<div style='font-weight: bold'>Host / catalog_tracks</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: TrackId (Guid).<br />LibraryId: Guid. ArtistId and<br />AlbumId: Guid?. Revision:<br />Int64. BeetsTrackId: Int64?.<br />Title, SortTitle,<br />RelativePath and Genre:<br />string?. TagAlbum and<br />TagAlbumArtist: optional<br />string overrides. An omitted<br />override inherits the album<br />value and an explicit null<br />clears it. TrackNumber,<br />DiscNumber, Year, and Rating:<br />Int32?. DurationTicks:<br />Int64?.</div>"]
    style 319 fill:#ffffff,stroke:#444444,color:#444444
    320["<div style='font-weight: bold'>Host / saved_playlists</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: PlaylistId (Guid).<br />LibraryId: Guid. Revision:<br />Int64. Name: string. Entries:<br />ordered { EntryId: Guid,<br />TrackId: Guid } list.</div>"]
    style 320 fill:#ffffff,stroke:#444444,color:#444444
    321["<div style='font-weight: bold'>Host / listening_records</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: stable PlayId or derived<br />library and track Guid for<br />favorites. LibraryId,<br />ListenerId and TrackId: Guid.<br />The shared profile is the<br />library ID. Kind: Play or<br />Favorite. Revision: Int64.<br />PlayedAtUtcTicks: Int64 for<br />plays. Deleted: Boolean on<br />retained tombstones.</div>"]
    style 321 fill:#ffffff,stroke:#444444,color:#444444
    322["<div style='font-weight: bold'>Host / shared_preferences</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: Guid derived from<br />library and preference key.<br />LibraryId: Guid. Kind:<br />SharedDefault. PreferenceKey:<br />string. RegistryVersion:<br />Int32. Revision: Int64. Live<br />records contain exactly one<br />of DurationTicks: Int64,<br />Flag: Boolean, or Text:<br />string. Deleted: Boolean on<br />retained tombstones.</div>"]
    style 322 fill:#ffffff,stroke:#444444,color:#444444
    323["<div style='font-weight: bold'>Host / registered_instances</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: InstanceId (Guid).<br />LibraryId: Guid. Role and<br />Status: string. Enrolled<br />desktops have Name and<br />AccessRole (Operator or<br />Listener). LastSeenUtcTicks:<br />optional Int64, updated<br />separately from the registry<br />revision. SyncthingDeviceId<br />and PendingMediaPairing:<br />string?. AndroidExport:<br />optional { Revision: Int64,<br />ShareId and ReceiverEndpoint:<br />string, CaseSensitivePaths:<br />Boolean, ReceiverRoot,<br />ApprovedSenderId and<br />InitialProfileId: string?,<br />InitialProfileRevision:<br />Int64?,<br />ReceiverAcceptedAtOffer:<br />Boolean?, ReceiverSharePhase<br />and ReceiverFailureCode:<br />string? }.</div>"]
    style 323 fill:#ffffff,stroke:#444444,color:#444444
    324["<div style='font-weight: bold'>Host / desktop_registry_heads</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: LibraryId (Guid).<br />Revision: Int64. Advances<br />with enrollment or revocation<br />in the same transaction as<br />the instance and operation<br />receipt.</div>"]
    style 324 fill:#ffffff,stroke:#444444,color:#444444
    325["<div style='font-weight: bold'>Host / beets_library_setup</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: LibraryId (Guid).<br />Revision: Int64. Pending<br />JSON: Origin and Operation<br />Guid, Fingerprint, optional<br />Prepared with StageId (Guid)<br />and catalog and configuration<br />SHA-256. Configuration JSON:<br />provisioned catalog, YAML and<br />music paths, naming template,<br />import behavior, and selected<br />approved plugin IDs.</div>"]
    style 325 fill:#ffffff,stroke:#444444,color:#444444
    326["<div style='font-weight: bold'>Host / library_jobs</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: JobId (Guid). LibraryId,<br />OriginInstanceId, and<br />OperationId: Guid. Kind and<br />Status: string. Revision:<br />Int64. UploadId: Guid?.<br />Review JSON: ordered sources,<br />edition and tag comparison,<br />public match IDs and private<br />release track identities.<br />ApprovedChoice BSON:<br />OperationId and ReviewItemId:<br />Guid, ReviewRevision: Int64,<br />Decision: string,<br />ProviderKey: string?, and<br />NativeMatch: optional<br />approved native match JSON.<br />NativeAttempted: Boolean?,<br />default false.<br />NativePreparation JSON:<br />private matched copy paths,<br />sizes and hashes in source<br />order. ImportPublication<br />BSON?: AlbumTitle (string)<br />and TrackCount (Int32) from<br />the committed reconciliation.<br />TrackTagEdit: TrackId (Guid),<br />ExpectedTrackRevision and<br />BeetsTrackId (Int64),<br />RelativePath (string), and<br />TagChanges and TagBaseline<br />(JSON strings).<br />LibraryMaintenance:<br />MaintenancePlanId (Guid),<br />MaintenanceMode (string),<br />AudioDeletionApproved<br />(Boolean). OrganizationCopies<br />JSON: ordered approved track,<br />destination, source length<br />and SHA-256. FailedFromPhase<br />and FailureCode: string?.<br />Retryable: Boolean?.<br />ExpectedRevision and<br />PublishedRevision: Int64?.<br />PublicationFingerprint:<br />SHA-256 of the reconciled<br />album observation.</div>"]
    style 326 fill:#ffffff,stroke:#444444,color:#444444
    327["<div style='font-weight: bold'>Host / library_maintenance_plans</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: PlanId (Guid). LibraryId<br />and OriginInstanceId: Guid.<br />Plan JSON: kind, catalog<br />revision, ordered track IDs<br />and exact moves or audio<br />paths. Targets JSON: ordered<br />track ID, native beets ID,<br />revision, and relative source<br />path. AudioFiles JSON:<br />ordered reviewed path, length<br />and SHA-256 for explicit<br />audio deletion. JobId or<br />BatchOperationId: Guid?<br />identifying the accepted<br />execution path.</div>"]
    style 327 fill:#ffffff,stroke:#444444,color:#444444
    328["<div style='font-weight: bold'>Host / library_batch_publications</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: (OriginInstanceId,<br />OperationId). BatchKey:<br />unique library, desktop and<br />batch ID. LibraryId,<br />OriginInstanceId,<br />OperationId, BatchId and<br />ReviewId: Guid.<br />BatchRevision: Int64.<br />EntryCount and<br />ImportPartCount: Int32.<br />Phase: Accepted, Running,<br />Published, Rejected or<br />Withdrawn. Status JSON<br />carries the authoritative<br />phase and result. A<br />withdrawal can reserve an<br />approval before admission.<br />NextPosition: Int32.<br />EntryAttempted: Boolean.<br />LockedPlaylists: Guid array<br />during execution.</div>"]
    style 328 fill:#ffffff,stroke:#444444,color:#444444
    329["<div style='font-weight: bold'>Host / library_batch_publication_entries</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: (PublicationKey,<br />Position). PublicationKey:<br />(OriginInstanceId,<br />OperationId). Position:<br />Int32. EntryOperationId:<br />Guid. Kind: typed change<br />discriminator. Payload JSON:<br />exact approved effects.<br />Optional TagTarget pins track<br />revision, beets ID and path.<br />Optional OrganizationCopies<br />records approved paths and<br />source fingerprints. Optional<br />TaggedFile records length and<br />SHA-256 after verified tag<br />edits. Optional ImportReview<br />JSON carries album candidates<br />and private match identities.<br />ImportReviewRevision: Int64<br />when reviewed. Optional<br />ImportChoice JSON records the<br />approved action and receipt.<br />Optional PreparedImport JSON<br />pins matched copy hashes.<br />Optional ObservedImport JSON<br />binds native album and track<br />readback to the choice<br />operation. An approval<br />withdrawn before admission<br />has no entries.</div>"]
    style 329 fill:#ffffff,stroke:#444444,color:#444444
    330["<div style='font-weight: bold'>Host / library_batch_import_parts</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: (PublicationKey,<br />Position, Index).<br />PublicationKey:<br />(OriginInstanceId,<br />OperationId). Position and<br />Index: Int32. Receipt JSON:<br />library, origin, approval,<br />entry, and file IDs and<br />ordinals. Recorded after the<br />approved hash and size<br />verify.</div>"]
    style 330 fill:#ffffff,stroke:#444444,color:#444444
    331["<div style='font-weight: bold'>Host / import_uploads</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: (LibraryId,<br />OriginInstanceId, UploadId).<br />All three IDs: Guid. Files:<br />ordered name, byte size and<br />SHA-256 records. JobId:<br />Guid?, set once after all<br />private copies verify.</div>"]
    style 331 fill:#ffffff,stroke:#444444,color:#444444
    332["<div style='font-weight: bold'>Host / operation_receipts</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: (OriginInstanceId,<br />OperationId). Both IDs: Guid.<br />IntentFingerprint: string.<br />Receipt: BSON document with<br />Type: string, Version: Int32,<br />and operation-specific<br />fields. Result is JSON for<br />receipt types that store a<br />serialized outcome.<br />PlaylistSaved carries<br />SourceKind: Int32, SourceId<br />and PlaylistId: Guid, and<br />PlaylistRevision and<br />FeedRevision: Int64.</div>"]
    style 332 fill:#ffffff,stroke:#444444,color:#444444
    333["<div style='font-weight: bold'>Host / revision_heads</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: LibraryId (Guid).<br />CurrentRevision and<br />MinRetainedRevision: Int64.</div>"]
    style 333 fill:#ffffff,stroke:#444444,color:#444444
    334["<div style='font-weight: bold'>Host / revision_changes</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: (LibraryId, Revision).<br />LibraryId, OriginInstanceId<br />and OperationId: Guid.<br />Revision: Int64. Changes:<br />versioned entity updates or<br />tombstones. A Track Delete<br />payload identifies _id,<br />LibraryId and removal<br />Revision.</div>"]
    style 334 fill:#ffffff,stroke:#444444,color:#444444
    335["<div style='font-weight: bold'>Host / notification_deliveries</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: (LibraryId, Revision,<br />RecipientInstanceId). Both<br />IDs: Guid. Revision: Int64.<br />Status: Pending or<br />Acknowledged.</div>"]
    style 335 fill:#ffffff,stroke:#444444,color:#444444
    336["<div style='font-weight: bold'>Host / catalog_replica_snapshots</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: (LibraryId,<br />RecipientInstanceId).<br />LibraryId,<br />RecipientInstanceId and<br />SnapshotId: Guid.<br />ExpectedCursor and<br />UpperRevision: Int64.<br />TotalCount: Int32.</div>"]
    style 336 fill:#ffffff,stroke:#444444,color:#444444
    337["<div style='font-weight: bold'>Host / catalog_replica_snapshot_rows</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: (LibraryId,<br />RecipientInstanceId, Offset).<br />Owner: library and recipient<br />key. Payload: source revision<br />and versioned entity.</div>"]
    style 337 fill:#ffffff,stroke:#444444,color:#444444
    338["<div style='font-weight: bold'>Host / device_exports</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: ExportId (Guid).<br />LibraryId and DeviceId: Guid.<br />ScopeKey: unique library,<br />device and profile key.<br />ShareId and ProfileId:<br />string. ProfileVersion and<br />ManifestRevision (staged<br />revision): Int64.<br />CaseSensitivePaths: Boolean.<br />PublicationState: string.<br />PreparedPreviewIdentity:<br />optional SHA-256 digest of<br />the private preview<br />descriptor.</div>"]
    style 338 fill:#ffffff,stroke:#444444,color:#444444
    339["<div style='font-weight: bold'>Host / device_export_entries</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: (ExportId,<br />hash(PathKey)). ExportId,<br />EntryId and SourceEntityId:<br />Guid. RelativePath and<br />PathKey: string. Ordinal:<br />Int32. SourceKind: Playlist<br />or Audio. Playlist: Format:<br />string, ContentIdentity:<br />string?, and ordered Tracks:<br />{ TrackId: Guid, Destination:<br />string, AudioStatus: Int32 }<br />references. Audio:<br />AudioStatus: Int32 and<br />optional IsDirect: Boolean.<br />An absent IsDirect is false<br />and the audio remains a<br />playlist dependency.</div>"]
    style 339 fill:#ffffff,stroke:#444444,color:#444444
    340["<div style='font-weight: bold'>Host / device_export_manifests</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: (LibraryId, DeviceId,<br />hash(ShareId)). LibraryId,<br />DeviceId and PublicationId:<br />Guid. ShareId: string.<br />Revision: Int64. Active<br />layout: ProfileId and<br />ProfileRevision, optional on<br />legacy manifests.</div>"]
    style 340 fill:#ffffff,stroke:#444444,color:#444444
    341["<div style='font-weight: bold'>Host / device_export_owned_files</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: (ManifestKey,<br />hash(PathKey)). ManifestKey,<br />PathKey, RelativePath and<br />ContentIdentity: string.<br />SourceEntityId: Guid.<br />SourceKind: Int32.</div>"]
    style 341 fill:#ffffff,stroke:#444444,color:#444444
    342["<div style='font-weight: bold'>Host / device_export_publication_journal</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: PublicationId (Guid).<br />ManifestKey: unique share<br />scope. LibraryId, DeviceId,<br />PlanId, OriginInstanceId and<br />OperationId: Guid. ProfileId:<br />string. PlanRevision,<br />ProfileRevision and<br />ManifestRevision: Int64.<br />Destination: receiver<br />registration snapshot.<br />NextStep, StepCount and<br />OwnedFileCount: Int32.<br />LayoutEntryCount: optional<br />Int32. NextProfileId and<br />NextProfileRevision: optional<br />reviewed assignment committed<br />after file effects.</div>"]
    style 342 fill:#ffffff,stroke:#444444,color:#444444
    343["<div style='font-weight: bold'>Host / device_export_publication_items</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: (PublicationId, Kind,<br />Ordinal). PublicationId:<br />Guid. Kind: Step, NextOwned<br />or LayoutEntry. Ordinal:<br />Int32. Payload: versioned<br />file operation, owned file,<br />or reviewed staged entry and<br />playlist digest.</div>"]
    style 343 fill:#ffffff,stroke:#444444,color:#444444
    344["<div style='font-weight: bold'>Host / device_export_scans</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: TransferId (the<br />PublicationId, Guid).<br />ManifestKey: registered share<br />scope. LibraryId and PlanId:<br />Guid. PlanRevision,<br />ManifestRevision and<br />Revision: Int64. Destination:<br />receiver registration<br />snapshot. State: queued,<br />awaiting receiver, completed,<br />blocked, or superseded.<br />Attempts: Int32. ItemCount,<br />FilesVerified and TotalFiles:<br />optional Int32. BytesVerified<br />and DueUtcTicks: Int64.<br />TotalBytes,<br />LastVerifiedUtcTicks and<br />LeaseUntilUtcTicks: optional<br />Int64. Optional LeaseId and<br />FailureCode.</div>"]
    style 344 fill:#ffffff,stroke:#444444,color:#444444
    345["<div style='font-weight: bold'>Host / device_export_scan_items</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: (TransferId,<br />hash(Path)). TransferId:<br />Guid. Path: string.<br />ContentIdentity: SHA-256 of<br />the requested file, or null<br />for removal. Bytes and<br />Version: optional sender<br />index evidence pinned before<br />observing the receiver.</div>"]
    style 345 fill:#ffffff,stroke:#444444,color:#444444
    346["<div style='font-weight: bold'>Host / pc_mirror_states</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: LibraryId (Guid).<br />Revision: Int64 for the<br />projection. Observations: by<br />ShareId, with native scope<br />fingerprint, control<br />revision, connection<br />generation, last verified<br />status and progress, and<br />optional pending operation<br />key.</div>"]
    style 346 fill:#ffffff,stroke:#444444,color:#444444
    347["<div style='font-weight: bold'>Host / store_schema</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: singleton 'store'.<br />StoreId: Guid. StoreRole:<br />Host. SchemaVersion: Int32.</div>"]
    style 347 fill:#ffffff,stroke:#444444,color:#444444

    318-. "<div>Optional AlbumArtistId</div><div style='font-size: 70%'></div>" .->317
    319-. "<div>Optional ArtistId</div><div style='font-size: 70%'></div>" .->317
    319-. "<div>Optional AlbumId</div><div style='font-size: 70%'></div>" .->318
    320-. "<div>Ordered entries by TrackId</div><div style='font-size: 70%'></div>" .->319
    321-. "<div>TrackId</div><div style='font-size: 70%'></div>" .->319
    326-. "<div>OriginInstanceId</div><div style='font-size: 70%'></div>" .->323
    326-. "<div>TrackId and expected track<br />revision for a tag edit</div><div style='font-size: 70%'></div>" .->319
    327-. "<div>Selected track IDs and<br />catalog revisions</div><div style='font-size: 70%'></div>" .->319
    326-. "<div>MaintenancePlanId binds the<br />reviewed effects</div><div style='font-size: 70%'></div>" .->327
    329-. "<div>PublicationKey and Position<br />identify the reviewed entry</div><div style='font-size: 70%'></div>" .->328
    330-. "<div>PublicationKey and Position<br />bind the exact verified file<br />manifest</div><div style='font-size: 70%'></div>" .->329
    328-. "<div>Approval, withdrawal and<br />per-entry operation<br />reservations</div><div style='font-size: 70%'></div>" .->332
    328-. "<div>LockedPlaylists prevents<br />competing edits during native<br />execution</div><div style='font-size: 70%'></div>" .->320
    327-. "<div>BatchOperationId reserves the<br />plan for the approved batch</div><div style='font-size: 70%'></div>" .->328
    329-. "<div>Maintenance plan supplies the<br />independently approved audio<br />paths and fingerprints</div><div style='font-size: 70%'></div>" .->327
    331-. "<div>OriginInstanceId</div><div style='font-size: 70%'></div>" .->323
    331-. "<div>JobId after accepted upload</div><div style='font-size: 70%'></div>" .->326
    326-. "<div>Submission and review<br />decision receipts by origin<br />and operation ID</div><div style='font-size: 70%'></div>" .->332
    326-. "<div>PublishedRevision when<br />reconciled</div><div style='font-size: 70%'></div>" .->334
    332-. "<div>OriginInstanceId</div><div style='font-size: 70%'></div>" .->323
    332-. "<div>Registry revision in an<br />enrollment or revocation<br />receipt</div><div style='font-size: 70%'></div>" .->324
    332-. "<div>Setup or configuration<br />operation and the committed<br />revision</div><div style='font-size: 70%'></div>" .->325
    332-. "<div>Feed revision in a playlist<br />save receipt</div><div style='font-size: 70%'></div>" .->334
    332-. "<div>Plan ID and original plan<br />revision in a device staging<br />receipt</div><div style='font-size: 70%'></div>" .->338
    334-. "<div>LibraryId and issued revision</div><div style='font-size: 70%'></div>" .->333
    334-. "<div>Versioned playlist updates</div><div style='font-size: 70%'></div>" .->320
    334-. "<div>Track upserts and deletion<br />tombstones</div><div style='font-size: 70%'></div>" .->319
    335-. "<div>LibraryId and revision to<br />deliver</div><div style='font-size: 70%'></div>" .->334
    335-. "<div>RecipientInstanceId</div><div style='font-size: 70%'></div>" .->323
    336-. "<div>RecipientInstanceId<br />identifies the only<br />authorized reader</div><div style='font-size: 70%'></div>" .->323
    336-. "<div>UpperRevision pins the<br />captured catalog</div><div style='font-size: 70%'></div>" .->333
    337-. "<div>Owner and offset identify an<br />immutable captured record</div><div style='font-size: 70%'></div>" .->336
    338-. "<div>Registered DeviceId</div><div style='font-size: 70%'></div>" .->323
    339-. "<div>ExportId</div><div style='font-size: 70%'></div>" .->338
    339-. "<div>SourceEntityId when<br />SourceKind is Playlist</div><div style='font-size: 70%'></div>" .->320
    339-. "<div>SourceEntityId when<br />SourceKind is Audio</div><div style='font-size: 70%'></div>" .->319
    340-. "<div>Registered DeviceId</div><div style='font-size: 70%'></div>" .->323
    341-. "<div>ManifestKey</div><div style='font-size: 70%'></div>" .->340
    341-. "<div>SourceEntityId when<br />SourceKind is Playlist</div><div style='font-size: 70%'></div>" .->320
    341-. "<div>SourceEntityId when<br />SourceKind is Audio</div><div style='font-size: 70%'></div>" .->319
    342-. "<div>PlanId and recorded plan<br />revision</div><div style='font-size: 70%'></div>" .->338
    342-. "<div>ManifestKey and base<br />ownership revision</div><div style='font-size: 70%'></div>" .->340
    343-. "<div>PublicationId</div><div style='font-size: 70%'></div>" .->342
    344-. "<div>ManifestKey and queued<br />ownership revision</div><div style='font-size: 70%'></div>" .->340
    344-. "<div>PlanId and published plan<br />revision</div><div style='font-size: 70%'></div>" .->338
    345-. "<div>TransferId and exact<br />published effects</div><div style='font-size: 70%'></div>" .->344
    332-. "<div>Reservation receipt before<br />file effects</div><div style='font-size: 70%'></div>" .->342
    332-. "<div>Committed device publication<br />and manifest revision</div><div style='font-size: 70%'></div>" .->340
    332-. "<div>Pending and completed PC<br />mirror controls</div><div style='font-size: 70%'></div>" .->346
    332-. "<div>Pairing reservation key and<br />the committed Android export<br />binding</div><div style='font-size: 70%'></div>" .->323
    346-. "<div>Directory revision advances<br />with changes in verified<br />Android folder status</div><div style='font-size: 70%'></div>" .->323

  end
```

## DirectPeerLiteDbEntities

```mermaid
graph LR
  linkStyle default fill:#ffffff

  subgraph diagram ["Direct peer LiteDB entities"]
    style diagram fill:#ffffff,stroke:#ffffff

    425["<div style='font-weight: bold'>Desktop / direct_peer_identity</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: singleton 'device'.<br />InstanceId: Guid. PublicKey:<br />byte array. KeyReference:<br />opaque OS key-store<br />reference. Revision: Int64.</div>"]
    style 425 fill:#ffffff,stroke:#444444,color:#444444
    426["<div style='font-weight: bold'>Desktop / direct_peer_proposals</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: ProposalId (Guid).<br />LibraryId, InitiatorId,<br />ResponderId and<br />BaselineSourceId: Guid.<br />PeerKeys and Nonces each<br />contain Initiator and<br />Responder bytes.<br />AllowedRecordKinds,<br />RecordDirections and<br />AudioDirections: bit sets.<br />ScopeDigest: SHA-256.<br />ExpiresAtUtcTicks: Int64.<br />Decisions contains<br />InitiatorDecision and<br />ResponderDecision. Revision:<br />Int64. RevocationProof<br />remains available even when<br />final approval was delayed.<br />Status follows signed<br />decisions and expiry.</div>"]
    style 426 fill:#ffffff,stroke:#444444,color:#444444
    427["<div style='font-weight: bold'>Desktop / direct_peer_agreements</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: AgreementId (same Guid<br />as ProposalId). LibraryId,<br />InitiatorId and ResponderId:<br />Guid. ScopeDigest and<br />Revision pin the source<br />proposal. State: Active or<br />Revoked. Optional LocalJob<br />contains JobId (Guid),<br />ExpectedAgreementRevision<br />(Int64), LocalCatalogId<br />(Guid), CatalogChoice (Int32)<br />and ReceivingRootId (nullable<br />Guid). PendingSnapshotId<br />identifies the staged<br />snapshot. Top-level<br />LocalCatalogId and<br />ActiveSnapshotId appear<br />together at publication.<br />BaselinePeerConfirmed is an<br />optional Boolean that records<br />the exact peer receipt,<br />default false.</div>"]
    style 427 fill:#ffffff,stroke:#444444,color:#444444
    428["<div style='font-weight: bold'>Desktop / direct_peer_admissions</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: (LocalInstanceId,<br />OperationId) as two string<br />UUIDs. RequestKind selects<br />the command. ProposalId:<br />Guid. Existing agreement<br />commands store an<br />IntentDigest and typed<br />Result. Offer Result contains<br />Delivered (Boolean),<br />CandidateId (Guid),<br />CandidateRevision (Int64) and<br />ResponderTicket (bytes).<br />Decision and revocation<br />Result contains Delivered,<br />LocallyApproved and<br />RemotelyApproved (Boolean),<br />ProofKind and Status (Int32),<br />and Revision (Int64). Sync<br />start Result contains JobId<br />(Guid). Conflict resolution<br />Result contains<br />VersionOperationId (Guid). An<br />audio request retains<br />TrackId, VersionOriginId,<br />VersionOperationId (Guid),<br />ExpectedRevision (Int64) and<br />an optional terminal<br />FailureCode. GetRemovalPlan<br />stores its reviewed local<br />catalog, catalog revision and<br />ordered track IDs in Result.</div>"]
    style 428 fill:#ffffff,stroke:#444444,color:#444444
    429["<div style='font-weight: bold'>Desktop / direct_peer_changes</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: (AgreementId,<br />OriginInstanceId, Sequence).<br />AgreementId, SnapshotId,<br />LibraryId, OriginInstanceId,<br />RootOperationId, OperationId<br />and RecordId: Guid. Sequence:<br />Int64. Kind: Int32. Parents<br />contain OriginInstanceId and<br />OperationId. VersionKey and<br />RecordKey index immutable<br />version and scoped record<br />history. AuthorKey scopes<br />locally authored delivery and<br />is null for received changes.<br />Tombstone: Boolean.<br />PayloadDigest: SHA-256.<br />Payload: versioned record<br />bytes.</div>"]
    style 429 fill:#ffffff,stroke:#444444,color:#444444
    430["<div style='font-weight: bold'>Desktop / direct_peer_receipts</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: (AgreementId,<br />OriginInstanceId,<br />OperationId). AgreementId,<br />SnapshotId, LibraryId,<br />OriginInstanceId, OperationId<br />and RecordId: Guid. Sequence:<br />Int64. Kind: Int32.<br />PayloadDigest: SHA-256.<br />Effect: Applied or<br />ConflictStored. Result:<br />optional conflict ID. The<br />original result survives<br />replay.</div>"]
    style 430 fill:#ffffff,stroke:#444444,color:#444444
    431["<div style='font-weight: bold'>Desktop / direct_peer_checkpoints</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: (AgreementId,<br />OriginInstanceId) as two<br />string UUIDs. AgreementId,<br />OriginInstanceId, LibraryId<br />and ActiveSnapshotId: Guid.<br />ThroughSequence: last<br />contiguous durable receive<br />position (Int64).<br />PeerAcknowledgedThrough:<br />highest verified<br />acknowledgment of local<br />delivery (Int64). Both<br />starting cursors commit with<br />baseline activation.</div>"]
    style 431 fill:#ffffff,stroke:#444444,color:#444444
    432["<div style='font-weight: bold'>Desktop / direct_peer_snapshots</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: (AgreementId,<br />SnapshotId) as two string<br />UUIDs. AgreementId,<br />SnapshotId, LibraryId,<br />SourceInstanceId and<br />TargetInstanceId: Guid.<br />ManifestDigest: SHA-256.<br />SourceThroughSequence: Int64.<br />NextOffset and RowCount:<br />Int32. State: Staging,<br />Verified or Activated.</div>"]
    style 432 fill:#ffffff,stroke:#444444,color:#444444
    433["<div style='font-weight: bold'>Desktop / direct_peer_snapshot_rows</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: (AgreementId,<br />SnapshotId, Offset).<br />AgreementId, SnapshotId and<br />RecordId: Guid. Offset and<br />Kind: Int32. RecordVersion:<br />Int64. Payload: verified<br />serialized catalog record<br />bytes.</div>"]
    style 433 fill:#ffffff,stroke:#444444,color:#444444
    434["<div style='font-weight: bold'>Desktop / direct_peer_audio_roots</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: ReceivingRootId (Guid).<br />Path: normalized absolute<br />path explicitly approved on<br />this desktop.</div>"]
    style 434 fill:#ffffff,stroke:#444444,color:#444444
    435["<div style='font-weight: bold'>Desktop / direct_peer_transfers</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: (AgreementId,<br />TransferId). AgreementId,<br />TransferId, LibraryId,<br />SourceInstanceId, TrackId,<br />VersionOriginId,<br />VersionOperationId and<br />ReceivingRootId: Guid.<br />RelativePath and<br />PendingFileKey: validated<br />receiver scope.<br />ReceivingRootPath: local<br />approved pathname once<br />publishing starts.<br />ContentDigest and<br />VerifiedPrefixDigest:<br />SHA-256. TotalBytes and<br />VerifiedBytes: Int64. State:<br />Offered, Staging, Publishing,<br />Available or<br />DestinationConflict.<br />PublishedAs: Available or<br />Existing.</div>"]
    style 435 fill:#ffffff,stroke:#444444,color:#444444
    436["<div style='font-weight: bold'>Desktop / direct_peer_files</div><div style='font-size: 70%; margin-top: 0px'>[LiteDB collection]</div><div style='font-size: 80%; margin-top:10px'>_id: (AgreementId, TrackId).<br />AgreementId, TrackId,<br />TransferId, LibraryId,<br />ReceivingRootId,<br />VersionOriginId and<br />VersionOperationId: Guid.<br />ReceivingRootPath and<br />LocalPathKey: verified local<br />root and relative file path.<br />TotalBytes: Int64.<br />ContentDigest: SHA-256.<br />State: Available.</div>"]
    style 436 fill:#ffffff,stroke:#444444,color:#444444

    426-. "<div>Binds both approvals to the<br />exact application identities</div><div style='font-size: 70%'></div>" .->425
    427-. "<div>Retains the accepted proposal<br />identity, digest, and<br />decisions</div><div style='font-size: 70%'></div>" .->426
    428-. "<div>Pins proposal command<br />receipts to the original<br />application intent</div><div style='font-size: 70%'></div>" .->426
    429-. "<div>Committed record effects<br />follow the agreed delivery<br />scope</div><div style='font-size: 70%'></div>" .->427
    430-. "<div>Pins the received origin,<br />operation, sequence, and<br />digest</div><div style='font-size: 70%'></div>" .->429
    431-. "<div>Advances with an applied<br />operation or durably retained<br />conflict</div><div style='font-size: 70%'></div>" .->430
    428-. "<div>Pins the exact locally<br />authored resolution version</div><div style='font-size: 70%'></div>" .->429
    433-. "<div>Pins verified rows to the<br />agreed snapshot and offset</div><div style='font-size: 70%'></div>" .->432
    432-. "<div>Activates the baseline and<br />starting checkpoint together</div><div style='font-size: 70%'></div>" .->431
    432-. "<div>Uses the approved source,<br />target and shared library</div><div style='font-size: 70%'></div>" .->427
    435-. "<div>Rechecks current audio<br />permissions and receiver<br />scope</div><div style='font-size: 70%'></div>" .->427
    427-. "<div>Selects one approved local<br />receiving directory</div><div style='font-size: 70%'></div>" .->434
    435-. "<div>Uses the original request<br />operation as the transfer ID</div><div style='font-size: 70%'></div>" .->428
    435-. "<div>Stages and publishes under<br />the approved local root</div><div style='font-size: 70%'></div>" .->434
    436-. "<div>Records the receipt of<br />verified published bytes</div><div style='font-size: 70%'></div>" .->435

  end
```

## SelfHosted

```mermaid
graph LR
  linkStyle default fill:#ffffff

  subgraph diagram ["Deployment View: Self-hosted"]
    style diagram fill:#ffffff,stroke:#ffffff

    subgraph 452 ["Designated PC"]
      style 452 fill:#ffffff,stroke:#444444,color:#444444

      453["<div style='font-weight: bold'>Library host</div><div style='font-size: 70%; margin-top: 0px'>[Container: ASP.NET Core and .NET 10]</div><div style='font-size: 80%; margin-top:10px'>Authenticated HTTP API and<br />owner of synchronized<br />application state.</div>"]
      style 453 fill:#ffffff,stroke:#444444,color:#444444
      454["<div style='font-weight: bold'>Host state</div><div style='font-size: 70%; margin-top: 0px'>[Container: LiteDB]</div><div style='font-size: 80%; margin-top:10px'>Registrations, beets job<br />journal, catalog, shared<br />preferences, and notification<br />delivery.</div>"]
      style 454 fill:#ffffff,stroke:#444444,color:#444444
    end

    subgraph 456 ["Registered desktop"]
      style 456 fill:#ffffff,stroke:#444444,color:#444444

      457["<div style='font-weight: bold'>Desktop app</div><div style='font-size: 70%; margin-top: 0px'>[Container: Avalonia 12 and .NET 10]</div><div style='font-size: 80%; margin-top:10px'>Local browsing, playback,<br />configuration, and user<br />actions.</div>"]
      style 457 fill:#ffffff,stroke:#444444,color:#444444
      460["<div style='font-weight: bold'>Desktop state</div><div style='font-size: 70%; margin-top: 0px'>[Container: LiteDB]</div><div style='font-size: 80%; margin-top:10px'>Cache, preferences, queue,<br />drafts, pending library<br />batches, and cursors.</div>"]
      style 460 fill:#ffffff,stroke:#444444,color:#444444
      462["<div style='font-weight: bold'>Plugin worker processes</div><div style='font-size: 70%; margin-top: 0px'>[Container: .NET 10 and versioned IPC]</div><div style='font-size: 80%; margin-top:10px'>Runs trusted local extensions<br />with desktop-user OS<br />permissions.</div>"]
      style 462 fill:#ffffff,stroke:#444444,color:#444444
      464["<div style='font-weight: bold'>Optional playback CLI process</div><div style='font-size: 70%; margin-top: 0px'>[Container: Process and structured stdio]</div><div style='font-size: 80%; margin-top:10px'>User-selected player or<br />adapter.</div>"]
      style 464 fill:#ffffff,stroke:#444444,color:#444444
    end

    subgraph 466 ["Android device"]
      style 466 fill:#ffffff,stroke:#444444,color:#444444

      467["<div style='font-weight: bold'>Android peer</div><div style='font-size: 70%; margin-top: 0px'>[Software System]</div><div style='font-size: 80%; margin-top:10px'>Syncthing-Fork receives a<br />device export. Musicolet<br />reads music and playlists.</div>"]
      style 467 fill:#ffffff,stroke:#444444,color:#444444
    end

    453-. "<div>Commits host state and<br />delivery state</div><div style='font-size: 70%'></div>" .->454
    457-. "<div>Sends authenticated commands<br />and sync requests</div><div style='font-size: 70%'>[HTTPS JSON]</div>" .->453
    453-. "<div>Forwards active Android peer<br />state</div><div style='font-size: 70%'></div>" .->457
    457-. "<div>Reads and commits desktop<br />state</div><div style='font-size: 70%'></div>" .->460
    457-. "<div>Exchanges telemetry,<br />declarations, commands, and<br />log events</div><div style='font-size: 70%'>[Versioned IPC]</div>" .->462
    457-. "<div>Invokes configured playback<br />actions</div><div style='font-size: 70%'></div>" .->464

  end
```

## DirectPeerDeployment

```mermaid
graph LR
  linkStyle default fill:#ffffff

  subgraph diagram ["Deployment View: Direct peers"]
    style diagram fill:#ffffff,stroke:#ffffff

    subgraph 468 ["Linux desktop"]
      style 468 fill:#ffffff,stroke:#444444,color:#444444

      469["<div style='font-weight: bold'>Desktop app</div><div style='font-size: 70%; margin-top: 0px'>[Container: Avalonia 12 and .NET 10]</div><div style='font-size: 80%; margin-top:10px'>Local browsing, playback,<br />configuration, and user<br />actions.</div>"]
      style 469 fill:#ffffff,stroke:#444444,color:#444444
      470["<div style='font-weight: bold'>Desktop state</div><div style='font-size: 70%; margin-top: 0px'>[Container: LiteDB]</div><div style='font-size: 80%; margin-top:10px'>Cache, preferences, queue,<br />drafts, pending library<br />batches, and cursors.</div>"]
      style 470 fill:#ffffff,stroke:#444444,color:#444444
    end

    subgraph 472 ["Windows desktop"]
      style 472 fill:#ffffff,stroke:#444444,color:#444444

      473["<div style='font-weight: bold'>Desktop app</div><div style='font-size: 70%; margin-top: 0px'>[Container: Avalonia 12 and .NET 10]</div><div style='font-size: 80%; margin-top:10px'>Local browsing, playback,<br />configuration, and user<br />actions.</div>"]
      style 473 fill:#ffffff,stroke:#444444,color:#444444
      476["<div style='font-weight: bold'>Desktop state</div><div style='font-size: 70%; margin-top: 0px'>[Container: LiteDB]</div><div style='font-size: 80%; margin-top:10px'>Cache, preferences, queue,<br />drafts, pending library<br />batches, and cursors.</div>"]
      style 476 fill:#ffffff,stroke:#444444,color:#444444
    end

    469-. "<div>Reads and commits desktop<br />state</div><div style='font-size: 70%'></div>" .->470
    473-. "<div>Discovers nearby instances<br />and exchanges mutually<br />approved records and audio<br />directly</div><div style='font-size: 70%'>[DNS-SD and authenticated TLS]</div>" .->469
    469-. "<div>Discovers nearby instances<br />and exchanges mutually<br />approved records and audio<br />directly</div><div style='font-size: 70%'>[DNS-SD and authenticated TLS]</div>" .->473
    473-. "<div>Reads and commits desktop<br />state</div><div style='font-size: 70%'></div>" .->476

  end
```

## BootstrapDispatch

```mermaid
graph LR
  linkStyle default fill:#ffffff

  subgraph diagram ["Dynamic View: Beets Man - Desktop app"]
    style diagram fill:#ffffff,stroke:#ffffff

    subgraph 7 ["Beets Man"]
      style 7 fill:#ffffff,stroke:#444444,color:#444444

      subgraph 8 ["Desktop app"]
        style 8 fill:#ffffff,stroke:#444444,color:#444444

        10["<div style='font-weight: bold'>Avalonia dispatcher adapter</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Applies all<br />application-driven<br />presentation updates on<br />UIThread.</div>"]
        style 10 fill:#ffffff,stroke:#444444,color:#444444
        11["<div style='font-weight: bold'>Presentation projection</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Owns active ViewModels,<br />shares playback state,<br />projects the latest<br />navigation and music result,<br />refreshes visible PC mirrors<br />independently of confirmed<br />Android transfers, and<br />delivers live alerts using<br />effective notification<br />settings.</div>"]
        style 11 fill:#ffffff,stroke:#444444,color:#444444
        15["<div style='font-weight: bold'>CQRS and Unit of Work</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Dispatches typed commands and<br />queries to exactly one<br />handler and returns a typed<br />outcome. Coordinates writes<br />by state owner.</div>"]
        style 15 fill:#ffffff,stroke:#444444,color:#444444
        16["<div style='font-weight: bold'>Desktop bootstrap</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Composes first-run and repair<br />commands, waits for the<br />explicit interactive setup<br />choice, and opens the active<br />workspace when configuration<br />is ready. Checkpoints<br />playback before releasing its<br />resources.</div>"]
        style 16 fill:#ffffff,stroke:#444444,color:#444444
        17["<div style='font-weight: bold'>Local configuration and settings</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Loads appsettings.json and<br />returns a JSON error location<br />for repair. Resolves<br />Appearance, playback, and<br />notification preferences.<br />Desktop-local UI whitespace<br />supplies the shared desktop<br />layout resources. Previews<br />reset against the local and<br />last-known shared layers.</div>"]
        style 17 fill:#ffffff,stroke:#444444,color:#444444
        27["<div style='font-weight: bold'>Playback coordinator</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Owns the active queue,<br />transport, and two<br />independently cueable decks.<br />Advances automatic<br />transitions from the outgoing<br />audio clock and restores an<br />opted-in saved playlist on<br />startup.</div>"]
        style 27 fill:#ffffff,stroke:#444444,color:#444444
        44["<div style='font-weight: bold'>Desktop repositories</div><div style='font-size: 70%; margin-top: 0px'>[Component: LiteDB adapter]</div><div style='font-size: 80%; margin-top:10px'>Maps owned desktop state and<br />materialized catalog queries<br />to local LiteDB collections.<br />Runs atomic local writes.</div>"]
        style 44 fill:#ffffff,stroke:#444444,color:#444444
        9["<div style='font-weight: bold'>Presentation boundary</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Avalonia binds MVVM Toolkit<br />ViewModels, typed CQRS<br />commands, adaptive Settings<br />navigation, and the wait<br />cursor for logically blocked<br />scopes.</div>"]
        style 9 fill:#ffffff,stroke:#444444,color:#444444
      end

      46["<div style='font-weight: bold'>Desktop state</div><div style='font-size: 70%; margin-top: 0px'>[Container: LiteDB]</div><div style='font-size: 80%; margin-top:10px'>Cache, preferences, queue,<br />drafts, pending library<br />batches, and cursors.</div>"]
      style 46 fill:#ffffff,stroke:#444444,color:#444444
    end

    46["<div style='font-weight: bold'>Desktop state</div><div style='font-size: 70%; margin-top: 0px'>[Container: LiteDB]</div><div style='font-size: 80%; margin-top:10px'>Cache, preferences, queue,<br />drafts, pending library<br />batches, and cursors.</div>"]
    style 46 fill:#ffffff,stroke:#444444,color:#444444

    16-. "<div>1. Requests startup<br />configuration and initializes<br />first-run defaults</div><div style='font-size: 70%'></div>" .->15
    15-. "<div>2. Validates file, paths and<br />restart settings</div><div style='font-size: 70%'></div>" .->16
    16-. "<div>3. Resolves JSON and local<br />paths</div><div style='font-size: 70%'></div>" .->17
    16-. "<div>4. Opens the repository<br />boundary after validation</div><div style='font-size: 70%'></div>" .->44
    44-. "<div>5. Opens the store and<br />verifies its schema</div><div style='font-size: 70%'></div>" .->46
    16-. "<div>6. Initializes playback for<br />the validated workspace</div><div style='font-size: 70%'></div>" .->15
    15-. "<div>7. Restores the existing<br />session and applies the<br />restart preference</div><div style='font-size: 70%'></div>" .->27
    15-. "<div>8. Publishes ready, first-run<br />or repair state</div><div style='font-size: 70%'></div>" .->11
    11-. "<div>9. Posts the matching startup<br />state</div><div style='font-size: 70%'></div>" .->10
    10-. "<div>10. Applies the startup state<br />on UIThread</div><div style='font-size: 70%'></div>" .->9

  end
```

## ContinuousMusicGrid

```mermaid
graph LR
  linkStyle default fill:#ffffff

  subgraph diagram ["Dynamic View: Beets Man - Desktop app"]
    style diagram fill:#ffffff,stroke:#ffffff

    subgraph 7 ["Beets Man"]
      style 7 fill:#ffffff,stroke:#444444,color:#444444

      subgraph 8 ["Desktop app"]
        style 8 fill:#ffffff,stroke:#444444,color:#444444

        10["<div style='font-weight: bold'>Avalonia dispatcher adapter</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Applies all<br />application-driven<br />presentation updates on<br />UIThread.</div>"]
        style 10 fill:#ffffff,stroke:#444444,color:#444444
        11["<div style='font-weight: bold'>Presentation projection</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Owns active ViewModels,<br />shares playback state,<br />projects the latest<br />navigation and music result,<br />refreshes visible PC mirrors<br />independently of confirmed<br />Android transfers, and<br />delivers live alerts using<br />effective notification<br />settings.</div>"]
        style 11 fill:#ffffff,stroke:#444444,color:#444444
        12["<div style='font-weight: bold'>Shared music grid</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Provides continuous virtual<br />scrolling, column gestures,<br />rating controls, occurrence<br />selection, drag, and<br />supported reorder for each<br />music surface.</div>"]
        style 12 fill:#ffffff,stroke:#444444,color:#444444
        13["<div style='font-weight: bold'>Music grid result index</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Owns in-memory ordered rows,<br />group bounds and stable<br />result identities for<br />catalog, draft and Queue<br />surfaces. Rejects ranges and<br />selections from superseded<br />results.</div>"]
        style 13 fill:#ffffff,stroke:#444444,color:#444444
        15["<div style='font-weight: bold'>CQRS and Unit of Work</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Dispatches typed commands and<br />queries to exactly one<br />handler and returns a typed<br />outcome. Coordinates writes<br />by state owner.</div>"]
        style 15 fill:#ffffff,stroke:#444444,color:#444444
        21["<div style='font-weight: bold'>Catalog queries</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Reads indexed personal and<br />selected peer catalog<br />projections and applies the<br />originating desktop's pending<br />maintenance and rating<br />changes. Sorts and groups<br />complete filtered music<br />results. Resolves playback<br />from committed paths.</div>"]
        style 21 fill:#ffffff,stroke:#444444,color:#444444
        44["<div style='font-weight: bold'>Desktop repositories</div><div style='font-size: 70%; margin-top: 0px'>[Component: LiteDB adapter]</div><div style='font-size: 80%; margin-top:10px'>Maps owned desktop state and<br />materialized catalog queries<br />to local LiteDB collections.<br />Runs atomic local writes.</div>"]
        style 44 fill:#ffffff,stroke:#444444,color:#444444
        9["<div style='font-weight: bold'>Presentation boundary</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Avalonia binds MVVM Toolkit<br />ViewModels, typed CQRS<br />commands, adaptive Settings<br />navigation, and the wait<br />cursor for logically blocked<br />scopes.</div>"]
        style 9 fill:#ffffff,stroke:#444444,color:#444444
      end

    end

    9-. "<div>1. Hosts the shared grid for<br />the selected music workspace</div><div style='font-size: 70%'></div>" .->12
    12-. "<div>2. Requests the filter, sort,<br />grouping and observed<br />viewport</div><div style='font-size: 70%'></div>" .->11
    11-. "<div>3. Opens the music result and<br />requests ranges of the same<br />identity</div><div style='font-size: 70%'></div>" .->15
    15-. "<div>4. Reads the exact surface<br />and result identity</div><div style='font-size: 70%'></div>" .->13
    13-. "<div>5. Binds the complete ordered<br />keys to the current catalog<br />and staged revisions</div><div style='font-size: 70%'></div>" .->21
    21-. "<div>6. Reads the indexed<br />projection on the owning<br />store lane</div><div style='font-size: 70%'></div>" .->44
    15-. "<div>7. Returns the ordered<br />boundaries and current range<br />or a typed stale outcome</div><div style='font-size: 70%'></div>" .->11
    11-. "<div>8. Schedules the matching<br />navigation and grid update</div><div style='font-size: 70%'></div>" .->10
    10-. "<div>9. Applies the current result<br />on UIThread with its retained<br />selection</div><div style='font-size: 70%'></div>" .->9
    12-. "<div>10. Selects or drags the<br />complete group from its<br />header</div><div style='font-size: 70%'></div>" .->11
    11-. "<div>11. Resolves exact group or<br />occurrence keys for the same<br />result</div><div style='font-size: 70%'></div>" .->15
    15-. "<div>12. Returns complete<br />membership in display order</div><div style='font-size: 70%'></div>" .->13

  end
```

## LibraryWorkspace

```mermaid
graph LR
  linkStyle default fill:#ffffff

  subgraph diagram ["Dynamic View: Beets Man - Desktop app"]
    style diagram fill:#ffffff,stroke:#ffffff

    subgraph 7 ["Beets Man"]
      style 7 fill:#ffffff,stroke:#444444,color:#444444

      subgraph 8 ["Desktop app"]
        style 8 fill:#ffffff,stroke:#444444,color:#444444

        10["<div style='font-weight: bold'>Avalonia dispatcher adapter</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Applies all<br />application-driven<br />presentation updates on<br />UIThread.</div>"]
        style 10 fill:#ffffff,stroke:#444444,color:#444444
        11["<div style='font-weight: bold'>Presentation projection</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Owns active ViewModels,<br />shares playback state,<br />projects the latest<br />navigation and music result,<br />refreshes visible PC mirrors<br />independently of confirmed<br />Android transfers, and<br />delivers live alerts using<br />effective notification<br />settings.</div>"]
        style 11 fill:#ffffff,stroke:#444444,color:#444444
        15["<div style='font-weight: bold'>CQRS and Unit of Work</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Dispatches typed commands and<br />queries to exactly one<br />handler and returns a typed<br />outcome. Coordinates writes<br />by state owner.</div>"]
        style 15 fill:#ffffff,stroke:#444444,color:#444444
        21["<div style='font-weight: bold'>Catalog queries</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Reads indexed personal and<br />selected peer catalog<br />projections and applies the<br />originating desktop's pending<br />maintenance and rating<br />changes. Sorts and groups<br />complete filtered music<br />results. Resolves playback<br />from committed paths.</div>"]
        style 21 fill:#ffffff,stroke:#444444,color:#444444
        23["<div style='font-weight: bold'>Playlist workspace</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Maintains ordered drafts,<br />publishes standalone or<br />hosted playlist versions, and<br />retains the exact save<br />receipt. Replays pending<br />saves and preserves drafts<br />after revision conflicts.</div>"]
        style 23 fill:#ffffff,stroke:#444444,color:#444444
        24["<div style='font-weight: bold'>Local library batch control</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Stores private changes and<br />the approved revision.<br />Standalone approval publishes<br />final rating, playlist, and<br />favorite values in one<br />transaction. Revert discards<br />local entries after<br />withdrawing any pending<br />approval.</div>"]
        style 24 fill:#ffffff,stroke:#444444,color:#444444
        25["<div style='font-weight: bold'>Library maintenance handlers</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Loads exact organization or<br />removal previews. Routes a<br />confirmation to the<br />registered host or preserves<br />the reviewed selection,<br />paths, and mode in the local<br />batch.</div>"]
        style 25 fill:#ffffff,stroke:#444444,color:#444444
        35["<div style='font-weight: bold'>Host library client</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Reads and writes authorized<br />host configuration, submits<br />library commands, controls<br />registered PC mirrors,<br />prepares and publishes<br />Android exports, and reads<br />and retries verified transfer<br />checkpoints over HTTPS.</div>"]
        style 35 fill:#ffffff,stroke:#444444,color:#444444
        37["<div style='font-weight: bold'>Record sync client</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Registers the provisioned<br />desktop and exposes the<br />roster. Applies incremental<br />pages and pinned replacement<br />snapshots, then acknowledges<br />the durable checkpoint.<br />Exposes offline<br />named-playlist comparisons at<br />the confirmed host revision<br />and records local resolution<br />choices for replay.</div>"]
        style 37 fill:#ffffff,stroke:#444444,color:#444444
        44["<div style='font-weight: bold'>Desktop repositories</div><div style='font-size: 70%; margin-top: 0px'>[Component: LiteDB adapter]</div><div style='font-size: 80%; margin-top:10px'>Maps owned desktop state and<br />materialized catalog queries<br />to local LiteDB collections.<br />Runs atomic local writes.</div>"]
        style 44 fill:#ffffff,stroke:#444444,color:#444444
        9["<div style='font-weight: bold'>Presentation boundary</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Avalonia binds MVVM Toolkit<br />ViewModels, typed CQRS<br />commands, adaptive Settings<br />navigation, and the wait<br />cursor for logically blocked<br />scopes.</div>"]
        style 9 fill:#ffffff,stroke:#444444,color:#444444
      end

      46["<div style='font-weight: bold'>Desktop state</div><div style='font-size: 70%; margin-top: 0px'>[Container: LiteDB]</div><div style='font-size: 80%; margin-top:10px'>Cache, preferences, queue,<br />drafts, pending library<br />batches, and cursors.</div>"]
      style 46 fill:#ffffff,stroke:#444444,color:#444444
    end

    46["<div style='font-weight: bold'>Desktop state</div><div style='font-size: 70%; margin-top: 0px'>[Container: LiteDB]</div><div style='font-size: 80%; margin-top:10px'>Cache, preferences, queue,<br />drafts, pending library<br />batches, and cursors.</div>"]
    style 46 fill:#ffffff,stroke:#444444,color:#444444

    9-. "<div>1. Requests a catalog view or<br />search</div><div style='font-size: 70%'></div>" .->15
    15-. "<div>2. Reads the selected Details<br />grid</div><div style='font-size: 70%'></div>" .->21
    21-. "<div>3. Queries indexed tracks,<br />availability and staged<br />maintenance</div><div style='font-size: 70%'></div>" .->44
    44-. "<div>4. Reads the catalog and the<br />active batch with their<br />independent revisions</div><div style='font-size: 70%'></div>" .->46
    15-. "<div>5. Publishes scoped rows and<br />selection</div><div style='font-size: 70%'></div>" .->11
    11-. "<div>6. Posts the current Library<br />projection</div><div style='font-size: 70%'></div>" .->10
    10-. "<div>7. Updates the grid beside<br />the active list pane</div><div style='font-size: 70%'></div>" .->9
    9-. "<div>8. Reviews the selected<br />tracks and confirms the<br />displayed maintenance plan</div><div style='font-size: 70%'></div>" .->15
    15-. "<div>9. Binds organize and removal<br />to ordered tracks, a catalog<br />revision, and an explicit<br />mode</div><div style='font-size: 70%'></div>" .->25
    25-. "<div>10. Reads exact paths and<br />selected-track share<br />membership, then submits the<br />approved plan when batch mode<br />is off</div><div style='font-size: 70%'></div>" .->35
    25-. "<div>11. Stages the approved<br />effect locally when batch<br />mode is on</div><div style='font-size: 70%'></div>" .->24
    15-. "<div>12. Observes the admitted<br />maintenance job by its ID</div><div style='font-size: 70%'></div>" .->35
    15-. "<div>13. Refreshes the active<br />track query at the published<br />catalog revision</div><div style='font-size: 70%'></div>" .->21
    15-. "<div>14. Projects local staging,<br />pending host work, or catalog<br />publication</div><div style='font-size: 70%'></div>" .->11
    11-. "<div>15. Posts the maintenance<br />result</div><div style='font-size: 70%'></div>" .->10
    10-. "<div>16. Returns to the Details<br />grid with the maintenance<br />status</div><div style='font-size: 70%'></div>" .->9
    9-. "<div>17. Drops selected tracks<br />into the Playlist list pane</div><div style='font-size: 70%'></div>" .->15
    15-. "<div>18. Updates the ordered draft</div><div style='font-size: 70%'></div>" .->23
    15-. "<div>19. Publishes the revised<br />list state</div><div style='font-size: 70%'></div>" .->11
    11-. "<div>20. Posts the list change</div><div style='font-size: 70%'></div>" .->10
    10-. "<div>21. Updates the list pane on<br />UIThread</div><div style='font-size: 70%'></div>" .->9
    9-. "<div>22. Opens the Sync Instances<br />tab and reviews<br />self-enrollment or peer<br />revocation</div><div style='font-size: 70%'></div>" .->15
    15-. "<div>23. Loads the roster or<br />submits the exact reviewed<br />desktop identity and registry<br />revision</div><div style='font-size: 70%'></div>" .->37
    37-. "<div>24. Returns redacted<br />identities, host permissions,<br />and the reviewed outcome</div><div style='font-size: 70%'></div>" .->15
    15-. "<div>25. Projects the roster while<br />keeping the selected instance<br />identity</div><div style='font-size: 70%'></div>" .->11
    11-. "<div>26. Posts registration<br />feedback and the system wait<br />pointer state</div><div style='font-size: 70%'></div>" .->10
    10-. "<div>27. Updates the Instances tab<br />and closes an acknowledged<br />review</div><div style='font-size: 70%'></div>" .->9
    9-. "<div>28. Opens Records and reviews<br />an offline edit or expired<br />committed cursor</div><div style='font-size: 70%'></div>" .->15
    15-. "<div>29. Reads scoped delivery and<br />staging observations or<br />submits the reviewed revision</div><div style='font-size: 70%'></div>" .->37
    37-. "<div>30. Keeps staged snapshot<br />pages and pending edits<br />separate from the committed<br />catalog</div><div style='font-size: 70%'></div>" .->44
    44-. "<div>31. Reads the original<br />ordered playlist versions and<br />the exact replay receipt</div><div style='font-size: 70%'></div>" .->46
    37-. "<div>32. Reports a staged count,<br />an acknowledged cursor, or a<br />durable offline decision</div><div style='font-size: 70%'></div>" .->15
    15-. "<div>33. Separates queued replay<br />from the accepted host<br />receipt and committed feed</div><div style='font-size: 70%'></div>" .->11
    11-. "<div>34. Posts scoped progress and<br />the latest acknowledged<br />result</div><div style='font-size: 70%'></div>" .->10
    10-. "<div>35. Renders Records,<br />comparison, and recovery<br />without replacing the<br />committed cursor during<br />staging</div><div style='font-size: 70%'></div>" .->9

  end
```

## GuidedImport

```mermaid
graph LR
  linkStyle default fill:#ffffff

  subgraph diagram ["Dynamic View: Beets Man - Desktop app"]
    style diagram fill:#ffffff,stroke:#ffffff

    subgraph 7 ["Beets Man"]
      style 7 fill:#ffffff,stroke:#444444,color:#444444

      subgraph 8 ["Desktop app"]
        style 8 fill:#ffffff,stroke:#444444,color:#444444

        10["<div style='font-weight: bold'>Avalonia dispatcher adapter</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Applies all<br />application-driven<br />presentation updates on<br />UIThread.</div>"]
        style 10 fill:#ffffff,stroke:#444444,color:#444444
        11["<div style='font-weight: bold'>Presentation projection</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Owns active ViewModels,<br />shares playback state,<br />projects the latest<br />navigation and music result,<br />refreshes visible PC mirrors<br />independently of confirmed<br />Android transfers, and<br />delivers live alerts using<br />effective notification<br />settings.</div>"]
        style 11 fill:#ffffff,stroke:#444444,color:#444444
        15["<div style='font-weight: bold'>CQRS and Unit of Work</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Dispatches typed commands and<br />queries to exactly one<br />handler and returns a typed<br />outcome. Coordinates writes<br />by state owner.</div>"]
        style 15 fill:#ffffff,stroke:#444444,color:#444444
        35["<div style='font-weight: bold'>Host library client</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Reads and writes authorized<br />host configuration, submits<br />library commands, controls<br />registered PC mirrors,<br />prepares and publishes<br />Android exports, and reads<br />and retries verified transfer<br />checkpoints over HTTPS.</div>"]
        style 35 fill:#ffffff,stroke:#444444,color:#444444
        9["<div style='font-weight: bold'>Presentation boundary</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Avalonia binds MVVM Toolkit<br />ViewModels, typed CQRS<br />commands, adaptive Settings<br />navigation, and the wait<br />cursor for logically blocked<br />scopes.</div>"]
        style 9 fill:#ffffff,stroke:#444444,color:#444444
      end

    end

    9-. "<div>1. Submits uploaded copies or<br />an import choice</div><div style='font-size: 70%'></div>" .->15
    15-. "<div>2. Submits the operation<br />without blocking navigation</div><div style='font-size: 70%'></div>" .->35
    15-. "<div>3. Publishes job identity and<br />current status</div><div style='font-size: 70%'></div>" .->11
    11-. "<div>4. Posts the import status</div><div style='font-size: 70%'></div>" .->10
    10-. "<div>5. Renders progress or tagged<br />choices</div><div style='font-size: 70%'></div>" .->9
    9-. "<div>6. Continues navigation or<br />requests a job refresh</div><div style='font-size: 70%'></div>" .->15
    15-. "<div>7. Reads the latest job<br />snapshot by identity</div><div style='font-size: 70%'></div>" .->35
    15-. "<div>8. Publishes only the<br />matching job revision</div><div style='font-size: 70%'></div>" .->11
    11-. "<div>9. Posts the scoped update</div><div style='font-size: 70%'></div>" .->10
    10-. "<div>10. Applies the job result<br />beside the active view</div><div style='font-size: 70%'></div>" .->9

  end
```

## PlaybackDispatch

```mermaid
graph LR
  linkStyle default fill:#ffffff

  subgraph diagram ["Dynamic View: Beets Man - Desktop app"]
    style diagram fill:#ffffff,stroke:#ffffff

    subgraph 7 ["Beets Man"]
      style 7 fill:#ffffff,stroke:#444444,color:#444444

      subgraph 8 ["Desktop app"]
        style 8 fill:#ffffff,stroke:#444444,color:#444444

        10["<div style='font-weight: bold'>Avalonia dispatcher adapter</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Applies all<br />application-driven<br />presentation updates on<br />UIThread.</div>"]
        style 10 fill:#ffffff,stroke:#444444,color:#444444
        11["<div style='font-weight: bold'>Presentation projection</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Owns active ViewModels,<br />shares playback state,<br />projects the latest<br />navigation and music result,<br />refreshes visible PC mirrors<br />independently of confirmed<br />Android transfers, and<br />delivers live alerts using<br />effective notification<br />settings.</div>"]
        style 11 fill:#ffffff,stroke:#444444,color:#444444
        15["<div style='font-weight: bold'>CQRS and Unit of Work</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Dispatches typed commands and<br />queries to exactly one<br />handler and returns a typed<br />outcome. Coordinates writes<br />by state owner.</div>"]
        style 15 fill:#ffffff,stroke:#444444,color:#444444
        27["<div style='font-weight: bold'>Playback coordinator</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Owns the active queue,<br />transport, and two<br />independently cueable decks.<br />Advances automatic<br />transitions from the outgoing<br />audio clock and restores an<br />opted-in saved playlist on<br />startup.</div>"]
        style 27 fill:#ffffff,stroke:#444444,color:#444444
        28["<div style='font-weight: bold'>SoundFlow strategy</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Owns two independently<br />cueable decks and processes<br />blend, master volume, and EQ.<br />Captures a bounded post-mix<br />window for waveform and<br />spectrum analysis outside the<br />render callback.</div>"]
        style 28 fill:#ffffff,stroke:#444444,color:#444444
        9["<div style='font-weight: bold'>Presentation boundary</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Avalonia binds MVVM Toolkit<br />ViewModels, typed CQRS<br />commands, adaptive Settings<br />navigation, and the wait<br />cursor for logically blocked<br />scopes.</div>"]
        style 9 fill:#ffffff,stroke:#444444,color:#444444
      end

    end

    9-. "<div>1. Submits typed playback<br />intent</div><div style='font-size: 70%'></div>" .->15
    15-. "<div>2. Runs a transport or mix<br />command</div><div style='font-size: 70%'></div>" .->27
    27-. "<div>3. Applies the deck and fade<br />decisions</div><div style='font-size: 70%'></div>" .->28
    15-. "<div>4. Publishes result</div><div style='font-size: 70%'></div>" .->11
    11-. "<div>5. Posts UI delta</div><div style='font-size: 70%'></div>" .->10
    10-. "<div>6. Applies current snapshot</div><div style='font-size: 70%'></div>" .->9

  end
```

## HostPublication

```mermaid
graph LR
  linkStyle default fill:#ffffff

  subgraph diagram ["Dynamic View: Beets Man - Library host"]
    style diagram fill:#ffffff,stroke:#ffffff

    2["<div style='font-weight: bold'>beets</div><div style='font-size: 70%; margin-top: 0px'>[Software System]</div><div style='font-size: 80%; margin-top:10px'>Owns music tagging,<br />organization, and the source<br />catalog.</div>"]
    style 2 fill:#ffffff,stroke:#444444,color:#444444

    subgraph 7 ["Beets Man"]
      style 7 fill:#ffffff,stroke:#444444,color:#444444

      subgraph 47 ["Library host"]
        style 47 fill:#ffffff,stroke:#444444,color:#444444

        49["<div style='font-weight: bold'>Versioned host API</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Authenticates registered<br />devices and dispatches host<br />work.</div>"]
        style 49 fill:#ffffff,stroke:#444444,color:#444444
        50["<div style='font-weight: bold'>Import staging</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Reserves an ordered manifest<br />for a registered desktop.<br />Validates each private copy<br />and accepts a durable import<br />job only after every file<br />matches the manifest.</div>"]
        style 50 fill:#ffffff,stroke:#444444,color:#444444
        51["<div style='font-weight: bold'>beets job coordinator</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Journals, executes, and<br />reconciles external library<br />writes.</div>"]
        style 51 fill:#ffffff,stroke:#444444,color:#444444
        62["<div style='font-weight: bold'>Album match preview</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Searches release metadata,<br />runs the native matcher in<br />disposable catalogs, and<br />compares suggested titles in<br />staged source order.</div>"]
        style 62 fill:#ffffff,stroke:#444444,color:#444444
        63["<div style='font-weight: bold'>Catalog and revision feed</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Publishes verified catalog<br />and shared user records in<br />consistent change pages and<br />snapshots.</div>"]
        style 63 fill:#ffffff,stroke:#444444,color:#444444
        67["<div style='font-weight: bold'>Notification queue</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Persists committed changes<br />and tracks acknowledged<br />recipients.</div>"]
        style 67 fill:#ffffff,stroke:#444444,color:#444444
        72["<div style='font-weight: bold'>Host repositories</div><div style='font-size: 70%; margin-top: 0px'>[Component: LiteDB adapter]</div><div style='font-size: 80%; margin-top:10px'>Maps authoritative documents,<br />operation receipts, revisions<br />and delivery records to host<br />LiteDB collections. Runs<br />atomic host writes.</div>"]
        style 72 fill:#ffffff,stroke:#444444,color:#444444
      end

      73["<div style='font-weight: bold'>Host state</div><div style='font-size: 70%; margin-top: 0px'>[Container: LiteDB]</div><div style='font-size: 80%; margin-top:10px'>Registrations, beets job<br />journal, catalog, shared<br />preferences, and notification<br />delivery.</div>"]
      style 73 fill:#ffffff,stroke:#444444,color:#444444
    end

    2["<div style='font-weight: bold'>beets</div><div style='font-size: 70%; margin-top: 0px'>[Software System]</div><div style='font-size: 80%; margin-top:10px'>Owns music tagging,<br />organization, and the source<br />catalog.</div>"]
    style 2 fill:#ffffff,stroke:#444444,color:#444444
    73["<div style='font-weight: bold'>Host state</div><div style='font-size: 70%; margin-top: 0px'>[Container: LiteDB]</div><div style='font-size: 80%; margin-top:10px'>Registrations, beets job<br />journal, catalog, shared<br />preferences, and notification<br />delivery.</div>"]
    style 73 fill:#ffffff,stroke:#444444,color:#444444

    49-. "<div>1. Accepts authenticated<br />album copies before an import</div><div style='font-size: 70%'></div>" .->50
    50-. "<div>2. Records the manifest and<br />accepts the job after copy<br />verification</div><div style='font-size: 70%'></div>" .->72
    51-. "<div>3. Previews candidate tags<br />when matching is enabled</div><div style='font-size: 70%'></div>" .->62
    49-. "<div>4. Accepts an authorized<br />guided import choice</div><div style='font-size: 70%'></div>" .->51
    51-. "<div>5. Resolves the staged input<br />and prepares verified matched<br />copies in private</div><div style='font-size: 70%'></div>" .->50
    51-. "<div>6. Records the approved<br />choice and prepared manifest<br />before a live beets attempt</div><div style='font-size: 70%'></div>" .->72
    72-. "<div>7. Commits job identity and<br />intent</div><div style='font-size: 70%'></div>" .->73
    51-. "<div>8. Executes or reconciles</div><div style='font-size: 70%'></div>" .->2
    51-. "<div>9. Publishes reconciled state</div><div style='font-size: 70%'></div>" .->63
    63-. "<div>10. Enqueues a committed<br />revision</div><div style='font-size: 70%'></div>" .->67
    63-. "<div>11. Saves reconciled catalog<br />changes, feed revision and<br />deliveries</div><div style='font-size: 70%'></div>" .->72
    72-. "<div>12. Commits publication as<br />one transaction</div><div style='font-size: 70%'></div>" .->73

  end
```

## AndroidArrival

```mermaid
graph LR
  linkStyle default fill:#ffffff

  subgraph diagram ["Dynamic View: Beets Man - Library host"]
    style diagram fill:#ffffff,stroke:#ffffff

    4["<div style='font-weight: bold'>Syncthing</div><div style='font-size: 70%; margin-top: 0px'>[Software System]</div><div style='font-size: 80%; margin-top:10px'>Moves media files between the<br />host and registered replicas.</div>"]
    style 4 fill:#ffffff,stroke:#444444,color:#444444

    subgraph 7 ["Beets Man"]
      style 7 fill:#ffffff,stroke:#444444,color:#444444

      subgraph 47 ["Library host"]
        style 47 fill:#ffffff,stroke:#444444,color:#444444

        49["<div style='font-weight: bold'>Versioned host API</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Authenticates registered<br />devices and dispatches host<br />work.</div>"]
        style 49 fill:#ffffff,stroke:#444444,color:#444444
        70["<div style='font-weight: bold'>Syncthing adapter</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Offers the approved send-only<br />folder. Verifies Android<br />receiver acceptance and scope<br />before and after index reads.<br />Reads PC mirror progress,<br />applies scoped controls, and<br />forwards live peer<br />transitions.</div>"]
        style 70 fill:#ffffff,stroke:#444444,color:#444444
        71["<div style='font-weight: bold'>Android arrival relay</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Publishes current registered<br />Android connections with live<br />arrival revisions. Reconciles<br />native restart or gaps<br />without replaying historical<br />arrivals.</div>"]
        style 71 fill:#ffffff,stroke:#444444,color:#444444
        72["<div style='font-weight: bold'>Host repositories</div><div style='font-size: 70%; margin-top: 0px'>[Component: LiteDB adapter]</div><div style='font-size: 80%; margin-top:10px'>Maps authoritative documents,<br />operation receipts, revisions<br />and delivery records to host<br />LiteDB collections. Runs<br />atomic host writes.</div>"]
        style 72 fill:#ffffff,stroke:#444444,color:#444444
      end

    end

    4["<div style='font-weight: bold'>Syncthing</div><div style='font-size: 70%; margin-top: 0px'>[Software System]</div><div style='font-size: 80%; margin-top:10px'>Moves media files between the<br />host and registered replicas.</div>"]
    style 4 fill:#ffffff,stroke:#444444,color:#444444

    70-. "<div>1. Reads live DeviceConnected<br />and DeviceDisconnected events</div><div style='font-size: 70%'></div>" .->4
    70-. "<div>2. Publishes the confirmed<br />connection after continuity<br />and registration checks</div><div style='font-size: 70%'></div>" .->71
    49-. "<div>3. Rechecks the authorized<br />Android bindings</div><div style='font-size: 70%'></div>" .->72
    49-. "<div>4. Returns the current<br />connection and live arrival<br />revision</div><div style='font-size: 70%'></div>" .->71

  end
```

## DirectPeerAgreement

```mermaid
graph LR
  linkStyle default fill:#ffffff

  subgraph diagram ["Dynamic View: Beets Man - Desktop app"]
    style diagram fill:#ffffff,stroke:#ffffff

    subgraph 7 ["Beets Man"]
      style 7 fill:#ffffff,stroke:#444444,color:#444444

      subgraph 8 ["Desktop app"]
        style 8 fill:#ffffff,stroke:#444444,color:#444444

        10["<div style='font-weight: bold'>Avalonia dispatcher adapter</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Applies all<br />application-driven<br />presentation updates on<br />UIThread.</div>"]
        style 10 fill:#ffffff,stroke:#444444,color:#444444
        11["<div style='font-weight: bold'>Presentation projection</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Owns active ViewModels,<br />shares playback state,<br />projects the latest<br />navigation and music result,<br />refreshes visible PC mirrors<br />independently of confirmed<br />Android transfers, and<br />delivers live alerts using<br />effective notification<br />settings.</div>"]
        style 11 fill:#ffffff,stroke:#444444,color:#444444
        15["<div style='font-weight: bold'>CQRS and Unit of Work</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Dispatches typed commands and<br />queries to exactly one<br />handler and returns a typed<br />outcome. Coordinates writes<br />by state owner.</div>"]
        style 15 fill:#ffffff,stroke:#444444,color:#444444
        22["<div style='font-weight: bold'>Track rating handler</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Reads the effective track<br />rating and routes<br />revision-pinned edits to the<br />standalone catalog,<br />authenticated host or local<br />library batch.</div>"]
        style 22 fill:#ffffff,stroke:#444444,color:#444444
        23["<div style='font-weight: bold'>Playlist workspace</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Maintains ordered drafts,<br />publishes standalone or<br />hosted playlist versions, and<br />retains the exact save<br />receipt. Replays pending<br />saves and preserves drafts<br />after revision conflicts.</div>"]
        style 23 fill:#ffffff,stroke:#444444,color:#444444
        24["<div style='font-weight: bold'>Local library batch control</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Stores private changes and<br />the approved revision.<br />Standalone approval publishes<br />final rating, playlist, and<br />favorite values in one<br />transaction. Revert discards<br />local entries after<br />withdrawing any pending<br />approval.</div>"]
        style 24 fill:#ffffff,stroke:#444444,color:#444444
        27["<div style='font-weight: bold'>Playback coordinator</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Owns the active queue,<br />transport, and two<br />independently cueable decks.<br />Advances automatic<br />transitions from the outgoing<br />audio clock and restores an<br />opted-in saved playlist on<br />startup.</div>"]
        style 27 fill:#ffffff,stroke:#444444,color:#444444
        38["<div style='font-weight: bold'>Listening record outbox</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Commits standalone favorites<br />and stable plays or stages<br />them for a configured host.<br />Private favorite edits stay<br />in the current batch. The<br />host outbox replays pinned<br />requests and preserves<br />conflicting drafts.</div>"]
        style 38 fill:#ffffff,stroke:#444444,color:#444444
        39["<div style='font-weight: bold'>Direct peer discovery</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Advertises and browses<br />opted-in Beets Man desktops<br />on the local link and returns<br />untrusted endpoint<br />candidates.</div>"]
        style 39 fill:#ffffff,stroke:#444444,color:#444444
        40["<div style='font-weight: bold'>Direct peer agreements</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Reviews the exact library and<br />permissions, verifies both<br />identity-bound decisions, and<br />persists the agreement or its<br />revocation.</div>"]
        style 40 fill:#ffffff,stroke:#444444,color:#444444
        41["<div style='font-weight: bold'>Direct peer channel</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Verifies the peer identity,<br />binds the channel to an<br />active agreement, and carries<br />versioned approval, record,<br />and audio messages.</div>"]
        style 41 fill:#ffffff,stroke:#444444,color:#444444
        42["<div style='font-weight: bold'>Direct peer replication</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Stages the selected library<br />baseline, exchanges committed<br />local operations, and<br />preserves competing versions<br />for explicit resolution.</div>"]
        style 42 fill:#ffffff,stroke:#444444,color:#444444
        44["<div style='font-weight: bold'>Desktop repositories</div><div style='font-size: 70%; margin-top: 0px'>[Component: LiteDB adapter]</div><div style='font-size: 80%; margin-top:10px'>Maps owned desktop state and<br />materialized catalog queries<br />to local LiteDB collections.<br />Runs atomic local writes.</div>"]
        style 44 fill:#ffffff,stroke:#444444,color:#444444
        9["<div style='font-weight: bold'>Presentation boundary</div><div style='font-size: 70%; margin-top: 0px'>[Component]</div><div style='font-size: 80%; margin-top:10px'>Avalonia binds MVVM Toolkit<br />ViewModels, typed CQRS<br />commands, adaptive Settings<br />navigation, and the wait<br />cursor for logically blocked<br />scopes.</div>"]
        style 9 fill:#ffffff,stroke:#444444,color:#444444
      end

    end

    9-. "<div>1. Standalone Sync navigation<br />opens discovery and reads the<br />local identity and visible<br />candidates</div><div style='font-size: 70%'></div>" .->15
    15-. "<div>2. Returns untrusted nearby<br />candidates and the persisted<br />discovery state</div><div style='font-size: 70%'></div>" .->39
    15-. "<div>3. Projects the first local<br />identity while retaining any<br />separately reviewed proposal</div><div style='font-size: 70%'></div>" .->11
    11-. "<div>4. Applies discovery state<br />and clears the logical wait<br />after local admission</div><div style='font-size: 70%'></div>" .->10
    9-. "<div>5. After the operator<br />compares the full fingerprint<br />shown on the other desktop,<br />submits the pinned revision<br />and terms digest</div><div style='font-size: 70%'></div>" .->15
    15-. "<div>6. Verifies the identities,<br />library and scope submitted<br />for review</div><div style='font-size: 70%'></div>" .->40
    40-. "<div>7. Verifies the matching<br />decision from the other<br />desktop</div><div style='font-size: 70%'></div>" .->41
    40-. "<div>8. Commits the active<br />agreement after both<br />decisions</div><div style='font-size: 70%'></div>" .->44
    15-. "<div>9. Admits the selected source<br />or destination and reads<br />baseline progress</div><div style='font-size: 70%'></div>" .->42
    15-. "<div>10. Shows the local storage<br />choice, then updates<br />background baseline progress<br />independently of the command<br />wait cursor</div><div style='font-size: 70%'></div>" .->11
    42-. "<div>11. Validates current record<br />permissions</div><div style='font-size: 70%'></div>" .->40
    42-. "<div>12. Pins the committed source<br />catalog and reads the durable<br />resume offset</div><div style='font-size: 70%'></div>" .->44
    42-. "<div>13. Pulls the agreed baseline<br />from the saved offset over<br />pinned TLS</div><div style='font-size: 70%'></div>" .->41
    42-. "<div>14. Publishes the verified<br />catalog and both starting<br />checkpoints atomically</div><div style='font-size: 70%'></div>" .->44
    42-. "<div>15. Exchanges the exact<br />manifest receipt after<br />durable publication</div><div style='font-size: 70%'></div>" .->41
    15-. "<div>16. Validates the local<br />catalog selection and rejects<br />revoked writes</div><div style='font-size: 70%'></div>" .->42
    22-. "<div>17. Appends authored ratings<br />only as part of a committed<br />library write</div><div style='font-size: 70%'></div>" .->42
    23-. "<div>18. Commits the selected<br />catalog's ordered playlist<br />and exact receipt with its<br />authored operation</div><div style='font-size: 70%'></div>" .->42
    27-. "<div>19. Restores the selected<br />shared queue binding and<br />replays saved order within<br />its agreement</div><div style='font-size: 70%'></div>" .->23
    27-. "<div>20. Resolves the selected<br />agreement's locally owned<br />media and commits the<br />observed play with its queue<br />checkpoint</div><div style='font-size: 70%'></div>" .->44
    24-. "<div>21. Publishes only the final<br />versions in the approved<br />local batch</div><div style='font-size: 70%'></div>" .->42
    38-. "<div>22. Commits favorite presence<br />or removal and stable<br />playback events on either<br />desktop</div><div style='font-size: 70%'></div>" .->42
    42-. "<div>23. Pulls committed<br />operations after the durable<br />origin cursor</div><div style='font-size: 70%'></div>" .->41
    42-. "<div>24. Commits received record<br />ancestry, the original<br />receipt and origin cursor</div><div style='font-size: 70%'></div>" .->44
    42-. "<div>25. Acknowledges the newly<br />committed contiguous position</div><div style='font-size: 70%'></div>" .->41
    9-. "<div>26. Reviews a missing track<br />from the shared Library and<br />confirms its exact media<br />version and receiving folder</div><div style='font-size: 70%'></div>" .->15
    15-. "<div>27. Approves the local<br />receiving directory and<br />admits the reviewed audio<br />request</div><div style='font-size: 70%'></div>" .->42
    42-. "<div>28. Queues the original<br />request and reads progress<br />independently of peer<br />connectivity</div><div style='font-size: 70%'></div>" .->44
    42-. "<div>29. Describes the exact<br />reviewed audio and pulls<br />bounded ranges over the<br />pinned connection</div><div style='font-size: 70%'></div>" .->41
    42-. "<div>30. Checks audio consent and<br />journals each verified prefix<br />after its bytes are flushed</div><div style='font-size: 70%'></div>" .->44
    42-. "<div>31. Pins the approved<br />destination and records its<br />existing or newly published<br />audio</div><div style='font-size: 70%'></div>" .->44
    15-. "<div>32. Shows each transfer's<br />verified status and refreshes<br />the Library's local<br />availability on return</div><div style='font-size: 70%'></div>" .->11
    27-. "<div>33. Reads the exact<br />received-file receipt and<br />verifies the bytes before<br />playback</div><div style='font-size: 70%'></div>" .->44
    15-. "<div>34. Reads the shared catalog<br />and retained conflicting<br />versions</div><div style='font-size: 70%'></div>" .->42
    9-. "<div>35. Compares the retained<br />versions and submits the<br />selected head with the exact<br />reviewed head set</div><div style='font-size: 70%'></div>" .->15
    9-. "<div>36. The Library ViewModel<br />sends the selected agreement<br />and local catalog with browse<br />and availability requests</div><div style='font-size: 70%'></div>" .->15
    15-. "<div>37. Routes Library browsing<br />and availability to the<br />selected agreement</div><div style='font-size: 70%'></div>" .->42
    42-. "<div>38. Reads committed editions<br />and the private batch at the<br />cursor's scoped revision</div><div style='font-size: 70%'></div>" .->44
    9-. "<div>39. Sends tag edits, playlist<br />drafts and batch approval<br />from the owning catalog<br />projections</div><div style='font-size: 70%'></div>" .->15
    15-. "<div>40. Reads and edits tags in<br />the selected shared catalog</div><div style='font-size: 70%'></div>" .->42
    24-. "<div>41. Approves the final<br />metadata and rating together<br />after private tag review</div><div style='font-size: 70%'></div>" .->42
    42-. "<div>42. Commits the shared<br />metadata with its locally<br />published job receipt</div><div style='font-size: 70%'></div>" .->44
    15-. "<div>43. Creates and confirms a<br />revisioned catalog-only<br />removal plan</div><div style='font-size: 70%'></div>" .->42
    24-. "<div>44. Publishes reviewed<br />removal tombstones only after<br />local batch approval</div><div style='font-size: 70%'></div>" .->42
    42-. "<div>45. Keeps the exact removal<br />preview, tombstones and local<br />job receipt in the selected<br />catalog</div><div style='font-size: 70%'></div>" .->44
    42-. "<div>46. Appends the reviewed<br />successor and exact command<br />receipt together</div><div style='font-size: 70%'></div>" .->44

  end
```
