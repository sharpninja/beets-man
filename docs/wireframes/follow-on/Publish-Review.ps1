<#
.SYNOPSIS
Publishes the follow-on Asset Review catalog from reusable SVG components and authored states.
.NOTES
2026-12-04, TR-SETTINGS-ARCH-001#ac-fluent-settings-components: Render adaptive Settings from the shared accepted form state.
2026-12-04, FR-PLAYQUEUE-001#ac-fullscreen-queue and FR-TRACKVERSION-001#ac-verified-modes: Show the correct recording and Play or Pause across shared transport layouts.
2026-12-04, FR-MUSICVIDEO-001#ac-video-choice and FR-MUSICVIDEO-001#ac-single-source-fallback: Render each selected video, its audio source and the cleared preference from the authored state.
2026-12-04, FR-PLAYBACKPROFILE-001#ac-track-details and FR-TRACKVERSION-001#ac-confirmed-versions: Retain the workflow's transport through dialog and layout changes. Reuse screen layouts across workflows with different playback states.
#>
[CmdletBinding(SupportsShouldProcess)]
param()

$ErrorActionPreference = 'Stop'
$docs = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$shared = [xml](Get-Content (Join-Path $docs 'wireframes/shared/follow-on-review.svg') -Raw)
$destination = Join-Path $docs 'design/follow-on'
$inputData = Import-PowerShellDataFile -LiteralPath (Join-Path $PSScriptRoot 'ReviewStates.psd1') -SkipLimitCheck

function ConvertTo-SvgText([string]$Value) {
    [Security.SecurityElement]::Escape($Value)
}

function Get-TextElement([int]$X,[int]$Y,[string]$Value,[string]$Style='') {
    "<text x='$X' y='$Y' class='$Style'>$(ConvertTo-SvgText $Value)</text>"
}

function Get-SvgRect([int]$X,[int]$Y,[int]$Width,[int]$Height,[string]$Style,[int]$Radius=6) {
    "<rect x='$X' y='$Y' width='$Width' height='$Height' rx='$Radius' class='$Style'/>"
}

function Get-ActionBar($Actions,[int]$X,[int]$Y,[string]$ButtonState='') {
    for ($index = 0; $index -lt $Actions.Count; $index++) {
        $name = $Actions[$index]
        $width = [Math]::Max(92,[int](7.6 * $name.Length + 32))
        $background = if ($index -eq 0) { "accent $ButtonState".Trim() } else { 'field' }
        $label = if ($index -eq 0) { 'white label' } else { 'label' }
        Get-SvgRect $X $Y $width 34 $background
        Get-TextElement ($X + 15) ($Y + 22) $name $label
        $X += $width + 12
    }
}

function Get-StatusElement($State,[int]$X,[int]$Y,[int]$Width) {
    if (!$State.Status) { return }
    $class = $State.Tone ?? 'selected'
    Get-SvgRect $X $Y $Width 38 $class
    Get-TextElement ($X + 13) ($Y + 24) $State.Status 'small'
}

function Get-MusicGrid($State,[int]$X,[int]$Y,[int]$Width) {
    $columns = @($State.Columns ?? @('Title','Contributing artist','Album','Length','Rating'))
    $fractions = $State.Fractions ?? $(switch ($columns.Count) {
        3 { @(0,0.47,0.78) }
        4 { @(0,0.36,0.62,0.83) }
        default { @(0,0.31,0.53,0.78,0.87) }
    })
    $rowHeight = $State.RowHeight ?? 37
    $listHeight = [Math]::Min(373,44 + $State.Rows.Count * $rowHeight)
    Get-SvgRect $X $Y $Width $listHeight 'surface'
    Get-SvgRect $X $Y $Width 38 'selected'
    for ($index = 0; $index -lt $columns.Count; $index++) {
        $cell = $X + [int]($Width * $fractions[$index])
        Get-TextElement ($cell + 11) ($Y + 25) $columns[$index] 'label'
        if ($index) { "<path d='M$cell,$Y v38' class='line'/>" }
    }
    for ($index = 0; $index -lt $State.Rows.Count; $index++) {
        $top = $Y + 38 + $index * $rowHeight
        $row = $State.Rows[$index]
        if ($row.StartsWith('@')) {
            Get-SvgRect ($X + 1) $top ($Width - 2) $rowHeight 'selected' 0
            Get-TextElement ($X + 12) ($top + 23) ([char]0x25BE + '  ' + $row.Substring(1)) 'label key'
            continue
        }
        if ($row.StartsWith('>')) {
            Get-SvgRect ($X + 1) $top ($Width - 2) $rowHeight 'selected' 0
            $row = $row.Substring(1)
        }
        $cells = $row.Split('|')
        for ($cell = 0; $cell -lt $columns.Count; $cell++) {
            $cellX = $X + 11 + [int]($Width * $fractions[$cell])
            $lines = @(if ($null -eq $cells[$cell]) { '' } else { $cells[$cell].Split('~') })
            for ($i = 0; $i -lt $lines.Count; $i++) {
                Get-TextElement $cellX ($top + 23 + 17 * $i) $lines[$i] 'small'
            }
        }
        "<path d='M$X,$($top + $rowHeight - 1) h$Width' class='line'/>"
    }
    if ($State.Scroll) {
        Get-SvgRect ($X + $Width - 9) ($Y + 42) 5 ($listHeight - 47) 'selected'
        Get-SvgRect ($X + $Width - 9) ($Y + $State.Scroll) 5 24 'accent'
    }
}

function Get-FormControl($State,[int]$X,[int]$Y,[int]$Width,[switch]$Cards,[switch]$Compact) {
    foreach ($item in $State.Fields) {
        $label,$value = $item.Split('|',2)
        $rowAction = if ($State.RowActions) { $State.RowActions[$label] }
        $valueX = $X + 221
        $valueY = $Y
        $labelY = $Y + 24
        $cardHeight = 44
        $rowHeight = 48
        if ($Compact) {
            $valueX = $X
            $valueY = $Y + 23
            $labelY = $Y + 16
            $cardHeight = 61
            $rowHeight = 65
        }
        if ($Cards) { Get-SvgRect ($X - 8) ($Y - 3) ($Width + 12) $cardHeight 'surface' }
        Get-TextElement $X $labelY $label 'label'
        if ($value -in @('On','Off')) {
            $isOn = $value -eq 'On'
            $switchStyle = if ($isOn) { 'accent' } else { 'field' }
            $switchThumb = if ($isOn) { $valueX + 29 } else { $valueX + 10 }
            Get-SvgRect $valueX ($valueY + 8) 39 20 $switchStyle 10
            "<circle cx='$switchThumb' cy='$($valueY + 18)' r='6' fill='#fff' stroke='#abb7ca'/>"
            Get-TextElement ($valueX + 51) ($valueY + 23) $value 'small'
        } else {
            $fieldWidth = $Width - ($valueX - $X)
            if ($rowAction) { $fieldWidth -= 117 }
            Get-SvgRect $valueX $valueY $fieldWidth 35 'field'
            Get-TextElement ($valueX + 11) ($valueY + 23) $value 'small'
            if ($rowAction) {
                $buttonX = $X + $Width - 105
                Get-SvgRect $buttonX $valueY 105 35 'field'
                Get-TextElement ($buttonX + 13) ($valueY + 23) $rowAction 'label'
            }
        }
        $Y += $rowHeight
    }
}

function Get-CompactSettingsSurface($State,$Transport) {
    "<rect width='700' height='680' fill='url(#page)'/>"
    Get-TextElement 25 31 'Beets Man' 'section'
    if ($State.Kind -ceq 'Dialog') {
        "<rect x='0' y='43' width='700' height='574' fill='#15243a' opacity='.38'/>"
    }
    Get-SvgRect 17 46 666 570 'surface' 12
    Get-TextElement 33 72 "‹ Settings / $($State.Category)" 'small key'
    Get-TextElement 32 111 $State.Title 'title'
    Get-FormControl $State 36 133 627 -Cards -Compact
    $actionsY = 143 + $State.Fields.Count * 65
    Get-ActionBar $State.Actions 36 $actionsY
    Get-StatusElement $State 35 ($actionsY + 43) 630
    "<path d='M22 630h656' class='line'/>"
    if ($State.Playing ?? $Transport.Playing ?? $false) {
        "<path d='M180 643h4v18h-4zM189 643h4v18h-4z' fill='#314965' data-transport-action='Pause'/>"
    } else {
        "<path d='M180 643v18l15-9z' fill='#314965' data-transport-action='Play'/>"
    }
    Get-TextElement 24 650 ($State.Track ?? $Transport.Track ?? 'Night Drive') 'label'
    Get-TextElement 24 670 ($State.Artist ?? $Transport.Artist ?? 'Aster and the Coast') 'small muted'
    $elapsed = $State.Elapsed ?? $Transport.Elapsed ?? '0:58'
    $duration = $State.Duration ?? $Transport.Duration ?? '3:46'
    $elapsedSeconds = [TimeSpan]::ParseExact($elapsed, 'm\:ss', [Globalization.CultureInfo]::InvariantCulture).TotalSeconds
    $durationSeconds = [TimeSpan]::ParseExact($duration, 'm\:ss', [Globalization.CultureInfo]::InvariantCulture).TotalSeconds
    $progressWidth = [int](350 * $elapsedSeconds / $durationSeconds)
    Get-SvgRect 212 650 350 4 'field' 2
    Get-SvgRect 212 650 $progressWidth 4 'accent' 2
    Get-TextElement 212 672 $elapsed 'small muted'
    Get-TextElement 527 672 $duration 'small muted'
    Get-SvgRect 595 650 66 4 'field' 2
    "<circle cx='637' cy='652' r='6' class='accent'/>"
}

function Get-VideoSurface($State) {
    $track = $State.Track ?? 'Night Drive'
    $artist = $State.Artist ?? 'Aster and the Coast'
    Get-SvgRect 278 183 585 338 'dark' 10
    if ($State.Video -eq 'Active') {
        "<path d='M278 395 425 257l65 40 110-71 143 93 120-37v177H278z' fill='#355b7b'/>"
        "<circle cx='741' cy='255' r='37' fill='#bdd6ed'/>"
        Get-TextElement 297 213 "$track · $($State.VideoTitle)" 'white label'
        "<rect x='294' y='467' width='552' height='3' fill='#b3bfca'/><rect x='294' y='467' width='150' height='3' fill='#e1373e'/>"
        "<path d='M302 482v20h4v-20zm8 0v20h4v-20z' fill='white'/>"
        Get-TextElement 724 499 'YouTube' 'white label'
    } else {
        Get-TextElement 306 235 $State.Video 'white section'
        Get-TextElement 306 270 "$track · $artist" 'white'
        "<path d='M320 365q35-68 70 0t70 0 70 0 70 0 70 0 70 0' fill='none' stroke='#91bafd' stroke-width='3'/>"
    }
    Get-TextElement 891 211 'Now playing' 'section'
    Get-TextElement 891 245 $track 'label'
    Get-TextElement 891 269 $artist 'small muted'
    $y = 317
    foreach ($field in $State.Fields) {
        $label,$value = $field.Split('|',2)
        "<g data-video-details='true'>"
        Get-TextElement 891 $y $label 'small key'
        if ($value) {
            $y += 21
            Get-TextElement 891 $y $value 'small'
        }
        '</g>'
        $y += 30
    }
}

function Get-StartupSurface($State) {
    $theme = if ($State.Theme -eq 'Dark') { 'startup-dark' } else { 'startup-light' }
    "<g class='$theme'>"
    Get-SvgRect 0 0 1200 760 'startup-background' 0
    if ($State.Kind -eq 'Splash') {
        $asset = Join-Path (Split-Path -Parent $docs) 'src/BeetsMan.Desktop/Assets/io.github.sharpninja.BeetsMan.png'
        $icon = [Convert]::ToBase64String([IO.File]::ReadAllBytes($asset))
        "<image x='548' y='202' width='104' height='104' href='data:image/png;base64,$icon'/>"
        "<g text-anchor='middle'>"
        Get-TextElement 600 375 $State.Title 'title'
        Get-TextElement 600 415 $State.Subtitle 'muted'
        "<a href='https://github.com/sharpninja/beets-man' target='_blank' aria-label='Open the Beets Man GitHub repository'>"
        Get-TextElement 600 485 'github.com/sharpninja/beets-man' 'key startup-link'
        '</a></g>'
        Get-SvgRect 480 442 240 4 'accent'
    } else {
        Get-TextElement 48 66 'Beets Man' 'section'
        Get-TextElement 48 137 $State.Title 'title'
        Get-TextElement 48 171 $State.Subtitle 'muted'
        Get-FormControl $State 49 207 795
        Get-ActionBar $State.Actions 49 451 $State.ButtonState
    }
    '</g>'
}

function Resolve-ReviewFrameState($State) {
    if (!$State.Template) { return $State }
    $source = $inputData.Storyboards.Frames | Where-Object { $_.Id -ceq $State.Template -and !$_.Template -and !$_.Reuse }
    if (!$source -or $source.Kind -cne $State.Kind) { throw "No matching frame template for $($State.Id)." }
    $frame = $source.Clone()
    foreach ($key in $State.Keys) { $frame[$key] = $State[$key] }
    $fields = @($frame.Fields | ForEach-Object { ($_ -split '\|',2)[0] })
    $overrides = $State.FieldOverrides ?? @{}
    foreach ($field in $overrides.Keys) {
        if ($field -cnotin $fields) { throw "Unknown field $field in template for $($State.Id)." }
    }
    $frame.Fields = @(foreach ($entry in $frame.Fields) {
        $label = ($entry -split '\|',2)[0]
        if ($overrides.ContainsKey($label)) { "$label|$($overrides[$label])" }
        else { $entry }
    })
    $frame
}

function Get-ReviewFrame($State,$Transport) {
    $frameId = ConvertTo-SvgText $State.Id
    $compact = $State.Kind -ceq 'CompactSettings'
    if ($compact) {
        $sourceId = $State.LayoutFrom
        $source = $inputData.Storyboards.Frames | Where-Object { $_.Id -ceq $sourceId -and $_.Kind -cin @('Form','Dialog') }
        if (!$source) { throw "No Settings form for compact frame $frameId." }
        $State = Resolve-ReviewFrameState $source
        if (!$State.Category) { throw "No Settings category for compact frame $frameId." }
        $width = 700
        $height = 680
    } else {
        $State = Resolve-ReviewFrameState $State
        $width = 1200
        $height = 760
    }
    $title = ConvertTo-SvgText $State.Title
    $parts = @(
        "<svg xmlns='http://www.w3.org/2000/svg' width='$width' height='$height' viewBox='0 0 $width $height' role='img' aria-labelledby='title' data-frame-id='$frameId'>"
        "<title id='title'>$title</title>"
        $shared.DocumentElement.defs.OuterXml
    )
    if ($compact) {
        $parts += @(Get-CompactSettingsSurface $State $Transport)
        $parts += '</svg>'
        return $parts -join "`n"
    }
    if ($State.Kind -in @('Splash','Setup')) {
        $parts += @(Get-StartupSurface $State)
        $parts += '</svg>'
        return $parts -join "`n"
    }
    if ($State.Kind -eq 'Full') {
        $parts += @(Get-SvgRect 0 0 1200 760 'dark' 0)
        $parts += @(Get-TextElement 47 113 $State.Title 'title white')
        $parts += @(Get-TextElement 48 148 $State.Subtitle 'small white')
        $parts += @(Get-ActionBar $State.Actions 47 171)
        $parts += "<path d='M55 419q31-118 62 0t62 0 62 0 62 0 62 0 62 0 62 0 62 0' fill='none' stroke='#a7c8ff' stroke-width='3'/>"
        if ($State.Rows) {
            $parts += @(Get-MusicGrid $State 680 171 461)
        }
        $parts += "<use href='#fullscreen-transport'/>"
        $parts += if ($State.Playing ?? $Transport.Playing ?? $false) {
            "<path d='M374 695h4v20h-4zM383 695h4v20h-4z' class='light' data-transport-action='Pause'/>"
        } else {
            "<path d='M374 695v20l16-10z' class='light' data-transport-action='Play'/>"
        }
        $parts += '</svg>'
        return $parts -join "`n"
    }
    $parts += @("<use href='#shell'/>","<use href='#transport'/>")
    $settings = $State.Category
    if ($settings) {
        $parts += "<use href='#settings-sidebar'/>"
        $selected = @{Library=159;Playback=197;Appearance=235;Notifications=273;Shortcuts=311;Plugins=349;Diagnostics=387}[$settings]
        if (!$selected) { throw "Unknown Settings category $settings." }
        $parts += @(Get-SvgRect 43 $selected 3 24 'accent')
    } else {
        $parts += "<use href='#sidebar'/>"
        $parts += @(Get-TextElement 265 91 'Library' 'label';Get-TextElement 365 91 'Queue' 'label';Get-TextElement 447 91 'Playlist' 'label';Get-TextElement 543 91 'Sync' 'label')
    }
    $parts += @(Get-TextElement 33 726 ($State.Track ?? $Transport.Track ?? 'Night Drive') 'label')
    $parts += @(Get-TextElement 33 746 ($State.Artist ?? $Transport.Artist ?? 'Aster and the Coast') 'small muted')
    $elapsed = $State.Elapsed ?? $Transport.Elapsed ?? '0:58'
    $duration = $State.Duration ?? $Transport.Duration ?? '3:46'
    $elapsedSeconds = [TimeSpan]::ParseExact($elapsed, 'm\:ss', [Globalization.CultureInfo]::InvariantCulture).TotalSeconds
    $durationSeconds = [TimeSpan]::ParseExact($duration, 'm\:ss', [Globalization.CultureInfo]::InvariantCulture).TotalSeconds
    $progressWidth = [int](405 * $elapsedSeconds / $durationSeconds)
    $parts += @(Get-SvgRect 392 721 $progressWidth 4 'accent' 2)
    $parts += "<circle cx='$($progressWidth + 392)' cy='723' r='6' class='accent'/>"
    $parts += @(Get-TextElement 383 747 $elapsed 'small muted')
    $parts += @(Get-TextElement 769 747 $duration 'small muted')
    $parts += if ($State.Playing ?? $Transport.Playing ?? $false) {
        "<path d='M355 714h4v18h-4zM364 714h4v18h-4z' fill='#314965'/>"
    } else {
        "<path d='M353 713v20l16-10z' fill='#314965'/>"
    }
    if ($State.Nav -and !$settings) {
        $navY = @{ Tracks=137;Artists=175;Albums=213;Genres=251;Years=289;Playlist=379;Settings=633 }[$State.Nav]
        if ($navY) {
            $parts += @(Get-SvgRect 40 $navY 3 23 'accent')
        }
    }
    $parts += "<path d='M245 106h922' class='line'/>"
    $parts += @(Get-TextElement 268 151 $State.Title 'title')
    if ($State.Subtitle -ne 'Settings') { $parts += @(Get-TextElement 269 177 $State.Subtitle 'small muted') }
    switch ($State.Kind) {
        'Grid' {
            if ($State.Actions) { $parts += @(Get-ActionBar $State.Actions 270 195) }
            $parts += @(Get-MusicGrid $State 270 244 878)
        }
        'Form' {
            $parts += @(Get-FormControl $State 272 207 875 -Cards:([bool]$settings))
            $parts += @(Get-ActionBar $State.Actions 272 553)
        }
        'Dialog' {
            $backdrop = @{Columns=@('Title','Contributing artist','Album','Length');Rows=@('Night Drive|Aster and the Coast|Open Water|3:46','Grey Streets|Juniper Line|Winter Signals|4:12','Orbit|Juniper Line|Winter Signals|3:14')}
            if ($settings -eq 'Shortcuts') {
                $shortcuts = $inputData.Storyboards.Frames | Where-Object Id -CEQ 'shortcuts-list'
                $parts += @(Get-FormControl $shortcuts 272 207 875)
            } else {
                $parts += @(Get-MusicGrid $backdrop 270 238 878)
            }
            $parts += "<rect x='16' y='58' width='1168' height='630' rx='12' fill='#15243a' opacity='.38'/>"
            $parts += @(Get-SvgRect 286 123 731 489 'surface' 14)
            $parts += @(Get-TextElement 316 171 $State.Title 'section')
            $parts += @(Get-TextElement 316 197 $State.Subtitle 'small muted')
            $parts += @(Get-FormControl $State 316 221 666)
            $parts += @(Get-ActionBar $State.Actions 316 548)
            $parts += @(Get-StatusElement $State 316 497 666)
        }
        'Video' {
            $parts += @(Get-VideoSurface $State)
            $parts += @(Get-ActionBar $State.Actions 276 545)
        }
        default { throw "Unknown frame layout: $($State.Kind)." }
    }
    if ($State.Kind -ne 'Dialog') { $parts += @(Get-StatusElement $State 269 634 879) }
    $parts += '</svg>'
    $parts -join "`n"
}

$inventory = Get-Content -Raw (Join-Path $docs 'stage-0/follow-on-requirements.json') | ConvertFrom-Json
$frames = @($inputData.Storyboards | ForEach-Object { $_.Frames })
if ($frames.Count -ne @($frames.Id | Sort-Object -Unique).Count) { throw 'Duplicate frame ID.' }
$manifest = [Collections.Generic.List[string]]::new()
$manifest.Add('# Beets Man follow-on design review')
$manifest.Add('')
$manifest.Add('Follow-on workflows for the observations requirement layer. Select a choice or a return to see the UI state after that action.')
$manifest.Add('')
$trace = [Collections.Generic.List[string]]::new()
$trace.Add('# Follow-on UI traceability')
$trace.Add('')
$trace.Add('The titles in the Asset Review catalog identify visible application states. The QBrain use-case criteria and planned contract cases are defined in the [requirement inventory](../../stage-0/follow-on-requirements.json).')
$trace.Add('')
$trace.Add('| QBrain use case | Storyboard | Frame | Step or branch | Functional criteria |')
$trace.Add('| --- | --- | --- | --- | --- |')
$written = @{}
foreach ($storyboard in $inputData.Storyboards) {
    $manifest.Add("### Sequence: $($storyboard.Title) {#$($storyboard.Id)}")
    $manifest.Add('')
    $localFrames = @($storyboard.Frames.Id)
    foreach ($frame in $storyboard.Frames) {
        if ($frame.Reuse -and @($frames | Where-Object { $_.Id -ceq $frame.Reuse -and !$_.Reuse }).Count -ne 1) {
            throw "Unknown reusable frame: $($frame.Reuse)"
        }
        $file = "frames/$($frame.Reuse ?? $frame.Id).svg"
        if (!$frame.Reuse) {
            $svg = Get-ReviewFrame $frame $storyboard.Transport
            $null = [xml]$svg
            $written[$file] = $svg
        }
        $manifest.Add(('- `{0}` {{#{1}}}' -f $file,$frame.Id))
        foreach ($transition in ($frame.To ?? @())) {
            $target = ($transition -split ': | -> ')[-1]
            if ($target -cnotin $localFrames) { throw "Unknown transition in $($storyboard.Id): $transition" }
            $manifest.Add("  - $transition")
        }
        $criteria = @(foreach ($entry in $frame.Criteria) {
            $fr,$criterion = $entry.Split('#',2)
            $record = $inventory.records | Where-Object id -CEQ $fr
            if ($criterion -cnotin $record.acceptanceCriteria.id) { throw "Unknown criterion $entry." }
            "``$entry``"
        })
        $trace.Add("| $($storyboard.Case) | ``$($storyboard.Id)`` | [$($frame.Id)]($file) | $($frame.Step) | $($criteria -join ', ') |")
    }
    $manifest.Add('')
}
$trace.Add('')
$trace.Add('Use case 20028 is an operator verification workflow. Its Windows unattended and opt-in LAN checks are covered by TEST-UNATTENDED-001.')
$trace.Add('')
$trace.Add('Track Details opens the same [Versions list](frames/version-links.svg) that starts the alternate-recording workflow. After verified media output, the [guided import review](frames/media-native-review.svg) hands its inspected file to the [native import workflow](frames/native-import.svg).')
if (!$PSCmdlet.ShouldProcess($destination,"Publish $($frames.Count) wireframes, storyboards and trace links")) { return }
New-Item -Path (Join-Path $destination 'frames') -ItemType Directory -Force | Out-Null
foreach ($name in $written.Keys) {
    ($written[$name] + "`n") | Set-Content -LiteralPath (Join-Path $destination $name) -NoNewline -Encoding utf8NoBOM
}
($manifest -join "`n").TrimEnd() | Set-Content -LiteralPath (Join-Path $destination '_manifest.md') -Encoding utf8NoBOM
$trace | Set-Content -LiteralPath (Join-Path $destination 'traceability.md') -Encoding utf8NoBOM
"Published $($inputData.Storyboards.Count) storyboards, $($frames.Count) frame nodes and $($written.Count) SVG files."
