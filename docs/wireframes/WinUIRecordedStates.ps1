<#
.SYNOPSIS
Authors WinUI wireframes for workflow states previously illustrated by implementation captures.
2026-11-28: Preserve playlist-backed queue, cached library, reconnect, and batch review behavior.
#>

function ConvertTo-WinUIGrid {
    param([int]$X,[int]$Y,[int]$Width,[string[]]$Headers,[int[]]$Columns,[string[]]$Rows,[int]$Selected=-1)
    $markup = [Text.StringBuilder]::new()
    $height = 42 + 38 * $Rows.Count
    $null = $markup.Append(('<rect width="{0}" height="{1}" rx="8" class="settings-card"/><rect x="1" y="1" width="{2}" height="40" rx="7" fill="#edf1f9"/>' -f $Width,$height,($Width-2)))
    for ($row = -1; $row -lt $Rows.Count; $row++) {
        $top = 42 + $row * 38
        $values = if ($row -lt 0) { $Headers } else { $Rows[$row].Split('|') }
        if ($row -ge 0) {
            if ($row -eq $Selected) {
                $null = $markup.Append(('<rect x="2" y="{0}" width="{1}" height="37" rx="4" fill="#e3ecfd"/><rect x="2" y="{2}" width="3" height="20" rx="1.5" fill="#185abd"/>' -f
                    $top,($Width-4),($top+8)))
            }
            $null = $markup.Append(('<line x1="1" y1="{0}" x2="{1}" y2="{0}" class="chrome-divider"/>' -f $top,($Width-1)))
        }
        $position = 13
        for ($column = 0; $column -lt $values.Count; $column++) {
            $text = ConvertTo-XmlText $values[$column]
            $weight = if ($row -lt 0) { 600 } else { 400 }
            $null = $markup.Append(('<text x="{0}" y="{1}" class="chrome-text" font-size="13" font-weight="{2}">{3}</text>' -f
                $position,($top+24),$weight,$text))
            $position += $Columns[$column]
        }
    }
    '<g transform="translate({0} {1})" data-fluent-pattern="ListDetails" role="table">{2}</g>' -f $X,$Y,$markup
}

function ConvertTo-WinUIButton {
    param([int]$X,[int]$Y,[int]$Width,[string]$Label,[switch]$Primary,[switch]$Disabled)
    $appearance = if ($Primary -and !$Disabled) { 'settings-primary' } else { 'settings-control' }
    $ink = if ($Primary -and !$Disabled) { 'settings-primary-text' } else { 'chrome-text' }
    $text = ConvertTo-XmlText $Label
    $blocked = if ($Disabled) { ' opacity=".48" aria-disabled="true"' } else { '' }
    '<g transform="translate({0} {1})" role="button" aria-label="{2}"{3}><rect width="{4}" height="34" rx="5" class="{5}"/><text x="{6}" y="22" text-anchor="middle" font-size="13" class="{7}">{2}</text></g>' -f
        $X,$Y,$text,$blocked,$Width,$appearance,($Width/2),$ink
}

function ConvertTo-WinUIMessage {
    param([int]$X,[int]$Y,[int]$Width,[string]$Message,[switch]$Warning)
    $text = ConvertTo-XmlText $Message
    $background = if ($Warning) { '#fff4dc' } else { '#eaf2fe' }
    $color = if ($Warning) { '#795400' } else { '#1b477e' }
    '<g transform="translate({0} {1})" data-fluent-pattern="InfoBar" role="status"><rect width="{2}" height="40" rx="6" fill="{3}"/><circle cx="20" cy="20" r="8" fill="{4}"/><text x="20" y="24" text-anchor="middle" fill="#fff" font-size="11" font-weight="600">i</text><text x="39" y="25" fill="{4}" font-size="13">{5}</text></g>' -f
        $X,$Y,$Width,$background,$color,$text
}

function ConvertTo-WinUIToggle {
    param([int]$X,[int]$Y,[string]$Label,[bool]$Enabled)
    $text = ConvertTo-XmlText $Label
    $fill = if ($Enabled) { '#185abd' } else { '#e6e9f0' }
    $knob = if ($Enabled) { 30 } else { 11 }
    $dot = if ($Enabled) { '#fff' } else { '#565b65' }
    $aria = $Enabled.ToString().ToLowerInvariant()
    '<g transform="translate({0} {1})" role="switch" aria-checked="{2}" aria-label="{3}"><rect y="-13" width="42" height="20" rx="10" fill="{4}" stroke="#a7b2c5"/><circle cx="{5}" cy="-3" r="6" fill="{6}"/><text x="52" y="1" class="chrome-text" font-size="13">{3}</text></g>' -f $X,$Y,$aria,$text,$fill,$knob,$dot
}

function ConvertTo-WinUIPlaybackState {
    param([string]$Track,[int]$Seconds,[bool]$Playing)
    $title = ConvertTo-XmlText $Track
    $elapsed = '{0}:{1:00}' -f [Math]::Floor($Seconds/60),($Seconds % 60)
    $played = [int](282 * $Seconds / 266)
    $handle = 841 + $played
    $symbol = if ($Playing) { 'M572 722v9m6-9v9' } else { 'M571 721l10 5-10 5z' }
    $action = if ($Playing) { 'Pause' } else { 'Play' }
    @"
<g data-fluent-region="transport">
  <rect x="12" y="704" width="1176" height="44" rx="10" class="chrome-surface"/>
  <rect x="29" y="713" width="27" height="27" rx="5" fill="#4163a1"/>
  <path d="M41 718v13m0-10 8-2" stroke="#fff" fill="none" stroke-width="1.5"/>
  <text x="67" y="731" class="chrome-text" font-size="13.5" font-weight="600">$title</text>
  <g aria-label="Previous"><path d="M527 721v10m9-10-8 5 8 5z" fill="none" stroke="#48536b" stroke-width="1.5"/></g>
  <g role="button" aria-label="$action"><rect x="557" y="711" width="36" height="30" rx="15" fill="#185abd"/><path d="$symbol" stroke="#fff" stroke-width="1.6" fill="none"/></g>
  <g aria-label="Next"><path d="M623 721v10m-9-10 8 5-8 5z" fill="none" stroke="#48536b" stroke-width="1.5"/></g>
  <g role="slider" aria-label="Track position" aria-valuemin="0" aria-valuemax="266" aria-valuenow="$Seconds" aria-valuetext="$elapsed of 4:26">
    <text x="821" y="731" class="chrome-muted" text-anchor="end" font-size="12">$elapsed</text>
    <rect x="841" y="724" width="282" height="4" rx="2" fill="#aab6c9"/>
    <rect x="841" y="724" width="$played" height="4" rx="2" fill="#185abd"/>
    <circle cx="$handle" cy="726" r="7" fill="#185abd" stroke="#fff" stroke-width="2"/>
    <text x="1168" y="731" class="chrome-muted" text-anchor="end" font-size="12">4:26</text>
  </g>
</g>
"@
}

function ConvertTo-WinUIContentDialog {
    param([string]$Title,[string]$Body,[string]$Actions,[int]$Y=195,[int]$Height=350)
    $label = ConvertTo-XmlText $Title
    $footer = $Height - 66
    @"
<rect x="0" y="48" width="1200" height="712" fill="#141d32" opacity=".48"/>
<g transform="translate(303 $Y)" role="dialog" aria-modal="true" aria-label="$label" data-fluent-pattern="ContentDialog">
  <rect width="594" height="$Height" rx="8" class="settings-card" filter="url(#dialog-elevation)"/>
  <text x="24" y="45" class="chrome-text" font-size="26" font-weight="600">$label</text>
  $Body
  <line x1="0" y1="$footer" x2="594" y2="$footer" class="chrome-divider"/>
  <g transform="translate(0 $footer)">$Actions</g>
</g>
"@
}

function ConvertTo-WinUIConfigurationRepair {
    param([int]$Width,[int]$Height,[string]$Path,[switch]$EditorOpened)
    $file = ConvertTo-XmlText $Path
    $message = if ($EditorOpened) { 'Save changes to the configuration file, then choose Retry.' }
        else { 'Correct the JSON in appsettings.json, then choose Retry.' }
    $x = ($Width - 640) / 2
    $y = 41 + ($Height - 41 - 330) / 2
    @"
<rect x="0" y="41" width="$Width" height="$($Height-41)" fill="#1f2e48" opacity=".47"/>
<g transform="translate($x $y)" role="dialog" aria-modal="true" aria-label="Configuration Repair" data-fluent-pattern="ContentDialog">
  <rect width="640" height="330" rx="8" class="settings-card" filter="url(#dialog-elevation)"/>
  <text x="22" y="46" class="chrome-text" font-size="26" font-weight="600">Configuration Repair</text>
  <text x="22" y="77" class="chrome-muted" font-size="14">Beets Man could not read its local configuration.</text>
  <rect x="22" y="97" width="596" height="88" rx="5" fill="#fde9e7"/>
  <path d="M23 103v76" fill="none" stroke="#8e3431" stroke-width="3"/>
  <text x="37" y="121" font-size="15" font-weight="600" fill="#8e3431">Configuration needs attention</text>
  <text x="37" y="146" font-size="14" fill="#8e3431">$message</text>
  <text x="37" y="169" font-size="14" fill="#8e3431">Line 23, byte column 4</text>
  <text x="22" y="211" class="chrome-muted" font-size="13" font-weight="600">Configuration file</text>
  <rect x="22" y="221" width="596" height="34" rx="5" class="settings-control"/>
  <text x="34" y="243" class="chrome-text" font-size="13">$file</text>
  <g transform="translate(538 275)" role="button" aria-label="Open configuration" data-control-id="SCR02.C02">
    <use href="#fluent-setting-action"/>
    <use href="#fluent-setting-file"/>
  </g>
  <g transform="translate(584 275)" role="button" aria-label="Retry" data-control-id="SCR02.C01">
    <rect width="34" height="34" rx="5" class="settings-primary"/>
    <path d="M13 10l-6 5 6 4v-3h5a5 5 0 0 1 0 10h-4v2h4a7 7 0 0 0 0-14h-5z" class="settings-primary-text"/>
  </g>
</g>
"@
}

function ConvertTo-WinUIRecordedDesktop {
    param([hashtable]$State)
    $title = ConvertTo-XmlText $State.title
    $heading = ConvertTo-XmlText $State.heading
    $stb = if ($State.storyboard) {
        ' data-storyboard-id="{0}" data-step-id="{0}-{1}"' -f $State.storyboard,$State.number
    } else { '' }
    $nav = ConvertTo-FluentNavigation $State.active $State.items
    $caption = ConvertTo-FluentTitle 1200 $State.context
    $transport = ConvertTo-WinUIPlaybackState -Track $State.track -Seconds $State.seconds -Playing $State.playing
    @"
<svg xmlns="http://www.w3.org/2000/svg" width="1200" height="760" viewBox="0 0 1200 760" role="img" aria-labelledby="title" data-design="winui-3" data-theme="light" data-screen-id="$($State.screen)" data-state-id="$($State.id)"$stb>
  <title id="title">$title</title>
  $tokens
  <g font-family="$font">
    <rect width="1200" height="760" fill="url(#mica-light)" data-fluent-pattern="Mica"/>
    $nav
    <rect x="198" y="50" width="988" height="644" rx="10" class="chrome-surface"/>
    <text x="224" y="111" class="chrome-text" font-size="32" font-weight="600">$heading</text>
    $($State.artwork)
    $transport
    $($State.dialog)
    $caption
  </g>
</svg>
"@
}

function ConvertTo-WinUIQueueArtwork {
    param([int]$Step)
    $baseRows = @('01|Harbor Lights|Lena Vale|4:26','02|Night Crossing|Lena Vale|3:46','03|Harbor Lights|Lena Vale|4:26')
    $queueRows = if ($Step -eq 14) { @('01|Harbor Lights|Lena Vale|4:26') } elseif ($Step -eq 22) {
        @('01|Harbor Lights|Lena Vale|4:26','02|Night Crossing|Lena Vale|3:46')
    } elseif ($Step -ge 19) {
        @('01|Harbor Lights|Lena Vale|4:26','02|Harbor Lights|Lena Vale|4:26','03|Night Crossing|Lena Vale|3:46')
    } else { $baseRows }
    $saved = if ($Step -eq 19) { ConvertTo-WinUIMessage 787 411 366 'Saved to playlist' } elseif ($Step -eq 22) {
        ConvertTo-WinUIMessage 787 411 366 'Removed from this queue'
    } else { '' }
    $backing = if ($Step -eq 14) { 'Queue' } else { 'Queue · Evening Queue' }
    $toggle = if ($Step -gt 14) { ConvertTo-WinUIToggle -X 788 -Y 218 -Label 'Auto-save playlist' -Enabled ($Step -ge 18 -and $Step -le 20) }
    $load = ConvertTo-WinUIButton -X 224 -Y 146 -Width 143 -Label 'Load into queue' -Primary:($Step -eq 14)
    $play = ConvertTo-WinUIButton -X 789 -Y 461 -Width 92 -Label Play -Primary:($Step -eq 15)
    $catalog = ConvertTo-WinUIGrid -X 224 -Y 200 -Width 530 -Headers @('#','Track','Artist','Length') -Columns @(55,210,140,100) -Rows $baseRows
    $queue = ConvertTo-WinUIGrid -X 787 -Y 244 -Width 366 -Headers @('#','Track','Artist','Length') -Columns @(44,132,112,70) -Rows $queueRows -Selected $(if ($Step -ge 19 -and $Step -le 21) { 1 } elseif ($Step -ge 16) { 0 } else { -1 })
    @"
<text x="224" y="136" class="chrome-muted" font-size="13">Saved playlist · 3 tracks</text>
$load
$catalog
<rect x="771" y="145" width="396" height="516" class="settings-card" rx="8"/>
<text x="788" y="182" class="chrome-text" font-size="20" font-weight="600">$backing</text>
$toggle
$queue
$saved
$play
"@
}

function ConvertTo-WinUIReconnectArtwork {
    param([int]$Step)
    $tracks = ConvertTo-WinUIGrid -X 224 -Y 203 -Width 527 -Headers @('Title','Artist','Album','Length') -Columns @(135,120,135,70) -Rows @(
        'Harbor Lights|Lena Vale|Northern Lines|4:26',
        'Night Crossing|Lena Vale|Northern Lines|3:46',
        'Blue Hour|Lena Vale|Northern Lines|3:58') -Selected 0
    $subtitle = if ($Step -eq 18) { 'Playlist' } else { 'Sync' }
    $controlInfo = if ($Step -eq 18) {
        '<text x="798" y="247" class="chrome-muted" font-size="13">Playlist name</text><rect x="798" y="258" width="337" height="38" rx="5" class="settings-control"/><text x="812" y="283" class="chrome-text" font-size="14">Night drive edits</text>'
    }
    else {
        '<text x="798" y="247" class="chrome-muted" font-size="13">Device</text><rect x="798" y="258" width="337" height="38" rx="5" class="settings-control"/><text x="812" y="283" class="chrome-text" font-size="14">Pixel 6</text><use href="#fluent-glyph-rule" x="1106" y="267"/><text x="798" y="329" class="chrome-muted" font-size="13">Music app</text><rect x="798" y="340" width="337" height="38" rx="5" class="settings-control"/><text x="812" y="365" class="chrome-text" font-size="14">Musicolet</text><use href="#fluent-glyph-rule" x="1106" y="349"/><rect x="798" y="411" width="337" height="74" rx="6" fill="#edf2fb" stroke="#aeb7c9" stroke-dasharray="5 4"/><text x="967" y="455" text-anchor="middle" class="chrome-muted" font-size="14">Drop tracks or playlists here</text>'
    }
    @"
<text x="224" y="149" class="chrome-muted" font-size="14">Music library</text>
$tracks
<rect x="771" y="151" width="396" height="512" rx="8" class="settings-card"/>
<text x="798" y="193" class="chrome-text" font-size="14">Playlist</text>
<text x="889" y="193" class="chrome-text" font-size="14">Queue</text>
<text x="973" y="193" class="chrome-text" font-size="14">Sync</text>
<rect x="$(if ($Step -eq 18) { 798 } else { 973 })" y="202" width="34" height="3" rx="1.5" fill="#185abd"/>
<text x="798" y="229" class="chrome-text" font-size="17" font-weight="600">$subtitle</text>
$controlInfo
"@
}

function ConvertTo-WinUIBatchArtwork {
    param([int]$Step)
    $pending = $Step -in 19,20,22,23
    $enabled = $Step -in 18,19,20,21,22,23
    $status = switch ($Step) {
        19 { '2 changes staged on this desktop' }
        20 { '2 changes staged on this desktop' }
        21 { 'Batch reverted' }
        23 { 'Waiting for approval acknowledgment' }
        24 { 'Batch committed' }
        25 { 'The shared catalog is up to date' }
        default { 'No pending changes' }
    }
    $toggle = ConvertTo-WinUIToggle -X 224 -Y 160 -Label 'Batch mode' -Enabled $enabled
    $notice = ConvertTo-WinUIMessage -X 224 -Y 195 -Width 932 -Message $status
    $review = if ($pending) { ConvertTo-WinUIButton -X 999 -Y 143 -Width 157 -Label 'Review changes' }
    $grid = ConvertTo-WinUIGrid -X 224 -Y 262 -Width 533 -Headers @('#','Title','Artist','Length') -Columns @(39,185,157,100) -Rows @(
        '01|Harbor Lights|Lena Vale|4:26','02|Night Crossing|Lena Vale|3:46','03|Blue Hour|Lena Vale|3:58') -Selected 0
    @"
$toggle
$review
$notice
$grid
<rect x="778" y="262" width="378" height="344" rx="8" class="settings-card"/>
<text x="798" y="299" class="chrome-text" font-size="20" font-weight="600">Playlist</text>
<text x="798" y="339" class="chrome-muted" font-size="13">Playlist name</text>
<rect x="798" y="350" width="333" height="35" rx="5" class="settings-control"/>
<text x="810" y="373" class="chrome-text" font-size="14">Evening batch</text>
<text x="798" y="420" class="chrome-text" font-size="14">1   Harbor Lights</text>
<text x="798" y="454" class="chrome-text" font-size="14">2   Night Crossing</text>
"@
}

function ConvertTo-WinUICacheArtwork {
    param([int]$Step)
    $online = $Step -eq 5
    $message = if ($online) { 'Library host connected' } else { 'Working offline · showing the cached catalog' }
    $info = ConvertTo-WinUIMessage -X 224 -Y 144 -Width 932 -Message $message -Warning:(!$online)
    $rows = @('Harbor Lights|Lena Vale|Northern Lines|Downloaded','Night Crossing|Lena Vale|Northern Lines|Pending download','Blue Hour|Lena Vale|Northern Lines|Downloaded')
    $selected = if ($Step -eq 7) { 1 } elseif ($Step -eq 8) { 0 } else { -1 }
    $grid = ConvertTo-WinUIGrid -X 224 -Y 204 -Width 932 -Headers @('Title','Contributing artist','Album','Availability') -Columns @(251,195,192,265) -Rows $rows -Selected $selected
    $play = ConvertTo-WinUIButton -X 224 -Y 389 -Width 92 -Label Play -Primary:($Step -eq 8) -Disabled:($Step -eq 7)
    $status = if ($Step -eq 7) {
        '<text x="332" y="411" class="chrome-muted" font-size="13">This track will be playable after it downloads.</text>'
    }
    "$info$grid$play$status"
}

function ConvertTo-WinUIRecordedFrame {
    param([string]$Relative)
    if ($Relative -ceq 'SCR56.svg') { $story = 'STB22'; $step = 20 }
    elseif ($Relative -cmatch '^frames/(?<story>STB\d+)/(?<index>\d+)-') {
        $story = $Matches.story
        $step = [int]$Matches.index
    }
    else { throw "Unsupported recorded workflow: $Relative" }

    $items = @(
        @{label='Overview';selected=$false},
        @{label='Artists';selected=$false},
        @{label='Albums';selected=$false},
        @{label='Tracks';selected=$true},
        @{label='Playlists';selected=$false},
        @{label='Saved playlists';heading=$true}
    )
    $state = @{
        storyboard=$story;number=('{0:00}' -f $step);screen='SCR08'
        active='Library';heading='Tracks';context='Studio desktop';items=$items
        title='Tracks';track='Harbor Lights';seconds=102;playing=$true
        artwork='';dialog=''
    }
    switch ($story) {
        'STB04' {
            $state.screen = if ($step -eq 14) { 'SCR05' } else { 'SCR13' }
            $state.heading = 'Evening Queue'
            $state.items += @{label='Evening Queue';selected=$true}
            $state.artwork = ConvertTo-WinUIQueueArtwork -Step $step
            $state.title = @(
                'Ordinary queue before loading Evening Queue','Evening Queue loaded with auto-save off',
                'First occurrence is playing with auto-save off','Playback seeked to 0:12 with auto-save off',
                'Playlist auto-save is on','Reordered queue saved to Evening Queue','Playback seeked to 0:16 with auto-save on',
                'Auto-save is off and published order is retained','An occurrence was removed from the local queue'
            )[$step-14]
            $state.playing = $step -ge 16
            $state.seconds = if ($step -ge 20) { 16 } elseif ($step -ge 17) { 12 } else { 0 }
        }
        'STB13' {
            $state.title = @('Host-connected tracks','Tracks from the cached catalog','Pending download disables playback',
                'Downloaded track is ready to play','Downloaded track is playing offline')[$step-5]
            $state.playing = $step -eq 9
            $state.seconds = 0
            $state.context = if ($step -eq 5) { 'Studio desktop' } else { 'Offline' }
            $state.artwork = ConvertTo-WinUICacheArtwork -Step $step
            if ($step -eq 9) {
                $state.screen = 'SCR12'
                $state.active = 'Now Playing'
                $state.heading = 'Now Playing'
                $state.items = @(@{label='Now Playing';selected=$true},@{label='Queue'},@{label='Mixer'})
                $state.artwork = (ConvertTo-WinUIMessage 224 144 932 'Playing the downloaded file · library is offline') + @"
<rect x="224" y="208" width="250" height="250" rx="10" fill="#304b8c"/>
<circle cx="349" cy="333" r="87" fill="#6d9adf"/>
<circle cx="349" cy="333" r="55" fill="none" stroke="#c7ddff" stroke-width="2"/>
<circle cx="349" cy="333" r="16" fill="#304b8c"/>
<text x="503" y="291" class="chrome-text" font-size="28" font-weight="600">Harbor Lights</text>
<text x="505" y="326" class="chrome-muted" font-size="17">Lena Vale · Northern Lines</text>
"@
            }
        }
        'STB21' {
            $state.screen = if ($step -in 18,19) { 'SCR11' } else { 'SCR05' }
            $state.title = switch ($step) {
                16 { 'Pixel 6 reconnects and is selected in Library Sync' }
                17 { 'Playback continues with the same device selected' }
                18 { 'The open playlist draft is named Night drive edits' }
                19 { 'The Sync list opens and focus returns to the retained draft' }
                20 { 'The draft is saved and Pixel 6 stays selected' }
                21 { 'The saved playlist and peer remain visible during playback' }
            }
            if ($step -in 20,21) { $state.items += @{label='Night drive edits';selected=$false} }
            $state.seconds = if ($step -in 17,21) { 107 } else { 102 }
            $state.artwork = ConvertTo-WinUIReconnectArtwork -Step $step
            if ($step -eq 19) {
                $edit = '<text x="25" y="80" class="chrome-muted" font-size="13">Playlist name</text><rect x="25" y="93" width="544" height="42" rx="5" fill="#fafbff" stroke="#185abd" stroke-width="2.5"/><text x="39" y="119" class="chrome-text" font-size="14">Night drive edits</text><path d="M139 102v21" stroke="#185abd"/><text x="25" y="175" class="chrome-text" font-size="14">1   Harbor Lights</text><text x="25" y="209" class="chrome-text" font-size="14">2   Night Crossing</text>'
                $actions = (ConvertTo-WinUIButton 340 16 105 Cancel) + (ConvertTo-WinUIButton 462 16 107 Save -Primary)
                $state.dialog = ConvertTo-WinUIContentDialog -Title 'Edit playlist' -Body $edit -Actions $actions
            }
        }
        'STB22' {
            $state.screen = if ($step -in 20,22,23) { 'SCR56' } else { 'SCR08' }
            $state.title = @(
                'Batch mode is off','Batch mode is on','Two playlists are staged locally','Review two staged playlist changes',
                'Batch was reverted and batch mode remains on','Review both playlist changes before leaving batch mode',
                'Waiting for acknowledgment of playlist batch approval','Playlist batch committed and batch mode is off',
                'Both committed playlists appear in the library'
            )[$step-17]
            if ($step -eq 25) {
                $state.items += @{label='Morning batch';selected=$false}, @{label='Evening batch';selected=$false}
            }
            $state.artwork = ConvertTo-WinUIBatchArtwork -Step $step
            if ($step -in 20,22,23) {
                $summary = ConvertTo-WinUIGrid -X 24 -Y 94 -Width 546 -Headers @('Change','Playlist') -Columns @(174,340) -Rows @(
                    'Save playlist|Morning batch','Save playlist|Evening batch')
                $busy = $step -eq 23
                $body = '<text x="24" y="77" class="chrome-muted" font-size="14">These changes are stored on this desktop.</text>' + $summary
                if ($busy) {
                    $body += '<circle cx="34" cy="242" r="8" fill="none" stroke="#185abd" stroke-width="2" stroke-dasharray="32 18"/><path d="m50 230 3 13 3-5 5-1z" fill="#185abd"/><text x="67" y="247" class="chrome-text" font-size="13">Waiting for approval acknowledgment</text>'
                }
                $actions = (ConvertTo-WinUIButton -X 24 -Y 16 -Width 126 -Label Cancel -Disabled:$busy) +
                    (ConvertTo-WinUIButton -X 309 -Y 16 -Width 119 -Label 'Revert batch' -Disabled:$busy) +
                    (ConvertTo-WinUIButton -X 442 -Y 16 -Width 128 -Label 'Commit batch' -Primary -Disabled:$busy)
                $heading = if ($step -eq 20) { 'Review library changes' } else { 'Review changes before turning off batch mode' }
                $state.dialog = ConvertTo-WinUIContentDialog -Title $heading -Body $body -Actions $actions
            }
        }
        default { throw "Unsupported recorded workflow: $Relative" }
    }
    $state.id = "$($state.screen).$story-$($state.number)"
    if ($Relative -ceq 'SCR56.svg') {
        $state.id = 'SCR56.S0'
        $state.storyboard = ''
        $state.title = 'Review library changes'
    }
    ConvertTo-WinUIRecordedDesktop $state
}
