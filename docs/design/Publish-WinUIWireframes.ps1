<#
.SYNOPSIS
Publishes the WinUI 3 visual review from the retained Beets Man screens and workflow states.
.DESCRIPTION
Reads the active manifest for the set of screens, frame IDs and transitions. Existing wireframes
provide the workflow data. Shared SVG components supply the updated shell, navigation and controls.
2026-11-28: Apply the Windows Settings patterns in TEST-SETTINGS-002#ac-fluent-settings-desktop
and carry the desktop workflow states forward for a new Asset Review pass.
#>
[CmdletBinding(SupportsShouldProcess)]
param([switch]$ResetManifest,[string]$PreviousManifestPath)

$ErrorActionPreference = 'Stop'
$font = 'Segoe UI Variable Text,Segoe UI,Inter,Liberation Sans,sans-serif'
$source = Join-Path $PSScriptRoot '../wireframes'
$target = Join-Path $PSScriptRoot 'winui'
$manifestPath = Join-Path $PSScriptRoot '_manifest.md'
$manifest = Get-Content -LiteralPath $manifestPath -Raw
$baseline = [regex]::Match($manifest, '(?ms)^- `(?:winui/)?SCR01\.svg`.*\z')
if (!$baseline.Success) { throw 'The active manifest is missing the screen inventory.' }
$assetPattern = '(?m)(?<=^- `)(?:winui/)?(?<page>(?:SCR\d+|frames/[A-Z0-9]+/[a-zA-Z0-9-]+)\.(?:svg|png))(?=`)'
$entries = @([regex]::Matches($baseline.Value,$assetPattern) | ForEach-Object { $_.Groups['page'].Value } | Sort-Object -Unique)
if (!$entries.Count) { throw 'The expected desktop review inventory is empty.' }
if ($ResetManifest -and !$PreviousManifestPath -and $baseline.Value -notmatch '(?m)^- `winui/SCR01\.svg`') {
    throw 'Provide PreviousManifestPath to retain the prior manifest before activating this review.'
}
$template = [xml](Get-Content -Raw -LiteralPath (Join-Path $source 'shared/winui-shell.svg'))
$settingsTemplate = [xml](Get-Content -Raw -LiteralPath (Join-Path $source 'shared/winui-settings.svg'))
$tokens = $template.SelectSingleNode("//*[@id='winui-tokens']").OuterXml +
    $settingsTemplate.SelectSingleNode("//*[@id='winui-settings-primitives']").OuterXml
$settingActions = $settingsTemplate.SelectSingleNode("//*[@id='winui-setting-actions']").OuterXml
$identity = $template.SelectSingleNode("//*[@id='winui-title-identity']").OuterXml
$caption = $template.SelectSingleNode("//*[@id='winui-caption-controls']").OuterXml
. (Join-Path $source 'WinUISettings.ps1')
. (Join-Path $source 'WinUIRecordedStates.ps1')

$light = @{
    '#f4f5f2'='#f4f6fb'; '#ffffff'='#ffffff'; '#202724'='#20212a'; '#4c5953'='#545762'
    '#1e312a'='#25324c'; '#365447'='#314568'; '#235943'='#185abd'; '#e0ede4'='#e5edfc'
    '#d4dbd5'='#dce0e9'; '#e9eeea'='#edf0f7'; '#f5f7f5'='#f6f8fc'; '#82968b'='#9ea8ba'
    '#2b473b'='#354360'; '#5a7968'='#72809c'; '#567165'='#67748b'; '#526b60'='#5d6e8f'
    '#a7d8b6'='#a4c7ff'; '#c5d8cd'='#d6deed'; '#d4e6d9'='#e2e9f7'; '#d7e6dd'='#dce5f6'
    '#a9dabc'='#168455'; '#c3d1c9'='#c9d5ea'; '#dbe7df'='#dfe6f5'; '#9ec9ab'='#91b3f4'
    '#deeee4'='#e4f3ed'; '#fff3d9'='#fff3d5'; '#fae8e3'='#fde9e7'; '#f8e9e7'='#fde9e7'
    '#3b554a'='#566783'; '#9bccac'='#b1ccff'; '#679d7d'='#6d99e5'
}
$dark = @{
    '#f4f5f2'='#1d202a'; '#ffffff'='#2a2e3a'; '#202724'='#f3f5fc'; '#4c5953'='#b8c2d5'
    '#1e312a'='#222937'; '#365447'='#344560'; '#235943'='#86b6ff'; '#e0ede4'='#273d5d'
    '#d4dbd5'='#4a5369'; '#e9eeea'='#323949'; '#82968b'='#69768d'
}

function ConvertTo-XmlText([string]$Value) {
    [Security.SecurityElement]::Escape($Value)
}

function Get-DrawnPosition([Xml.XmlElement]$Element) {
    $names = switch ($Element.LocalName) {
        'circle' { @('cx','cy') }
        'ellipse' { @('cx','cy') }
        'line' { @('x1','y1') }
        default { @('x','y') }
    }
    if ($Element.HasAttribute($names[0]) -and $Element.HasAttribute($names[1])) {
        return @([double]$Element.GetAttribute($names[0]),[double]$Element.GetAttribute($names[1]))
    }
    $match = [regex]::Match($Element.GetAttribute('transform'),'translate\(\s*(-?[\d.]+)[ ,]+(-?[\d.]+)')
    if (!$match.Success -and $Element.LocalName -ceq 'path') {
        $match = [regex]::Match($Element.GetAttribute('d'),'^\s*[Mm]\s*(-?[\d.]+)[ ,]+(-?[\d.]+)')
    }
    if ($match.Success) { return @([double]$match.Groups[1].Value,[double]$match.Groups[2].Value) }
    if ($Element.LocalName -ceq 'g' -and $Element.HasAttribute('role')) {
        $first = $Element.SelectSingleNode(".//*[@x and @y]")
        if ($first) { return Get-DrawnPosition $first }
    }
    @(-1,-1)
}

function Get-ShellRegion([Xml.XmlElement]$Element,[hashtable]$Layout) {
    $role = $Element.GetAttribute('role')
    if ($role -cin @('table','grid','treegrid','rowgroup','row','columnheader','cell','dialog','menu')) { return 'body' }
    if ($Element.HasChildNodes -and $Element.SelectSingleNode(".//*[@role='table' or @role='grid' or @role='treegrid' or @role='columnheader' or @role='rowgroup' or @role='row' or @role='cell']")) {
        return 'body'
    }
    $x,$y = Get-DrawnPosition $Element
    $width = $Element.GetAttribute('width')
    $height = $Element.GetAttribute('height')
    if ($Element.LocalName -ceq 'rect' -and $x -eq 0 -and $y -eq 0 -and $width -eq $Layout.width) {
        if ($height -eq $Layout.height -and $Element.GetAttribute('fill').StartsWith('rgba(')) { return 'body' }
        if ($height -eq '65' -or ($height -eq $Layout.height -and $Element.GetAttribute('fill') -in '#f4f5f2','#1e312a','#ffffff')) {
            return 'chrome'
        }
    }
    if ($y -ge 0 -and $y -lt $Layout.chromeHeight) { return 'chrome' }
    if ($Layout.hasPlayer -and $y -ge 646) {
        if ($y -eq 646 -and $x -eq 0) { return 'chrome' }
        return 'player'
    }
    if ($Layout.hasTabs -and $y -ge 65 -and $y -le 114) { return 'chrome' }
    if ($Layout.hasRail -and $x -ge 0 -and $x -lt 184 -and $y -ge 65) { return 'chrome' }
    'body'
}

function Select-FrameRegion([Xml.XmlElement]$Element,[string]$Region,[hashtable]$Layout) {
    $elementChildren = @($Element.ChildNodes | Where-Object NodeType -CEQ 'Element')
    if ($Element.LocalName -ceq 'g' -and !$Element.HasAttribute('transform') -and !$Element.HasAttribute('role') -and $elementChildren.Count) {
        $clone = $Element.CloneNode($false)
        foreach ($child in $elementChildren) {
            $selected = Select-FrameRegion $child $Region $Layout
            if ($selected) { $null = $clone.AppendChild($selected) }
        }
        if ($clone.HasChildNodes) { return $clone }
        return
    }
    if ((Get-ShellRegion $Element $Layout) -ceq $Region) { return $Element.CloneNode($true) }
}

function Format-FluentDialog([Xml.XmlElement]$Body,[hashtable]$Layout) {
    if (!$Body) { return }
    $overlays = @($Body.SelectNodes(".//*[local-name()='rect'][@x='0'][@y='0']") | Where-Object {
        $_.GetAttribute('width') -eq $Layout.width -and $_.GetAttribute('height') -eq $Layout.height -and
        $_.GetAttribute('fill').StartsWith('rgba(')
    })
    foreach ($overlay in $overlays) {
        $panel = $overlay.NextSibling
        $overlay.SetAttribute('fill','#141d32')
        $overlay.SetAttribute('opacity','.46')
        $overlay.SetAttribute('data-fluent-region','dialog-scrim')
        $measurements = @{
            x= -$Layout.translateX / $Layout.scaleX
            y= (48 - $Layout.translateY) / $Layout.scaleY
            width=1200 / $Layout.scaleX
            height=712 / $Layout.scaleY
        }
        foreach ($key in $measurements.Keys) {
            $overlay.SetAttribute($key,$measurements[$key].ToString('0.###',[Globalization.CultureInfo]::InvariantCulture))
        }
        if ($panel -is [Xml.XmlElement] -and $panel.LocalName -ceq 'g' -and $panel.HasAttribute('aria-label')) {
            $panel.SetAttribute('data-fluent-pattern','ContentDialog')
            $panel.SetAttribute('role','dialog')
            $panel.SetAttribute('aria-modal','true')
            $surface = $panel.SelectSingleNode("*[local-name()='rect']")
            if ($surface) { $surface.SetAttribute('filter','url(#dialog-elevation)') }
        }
    }
}

function Format-FramePalette([Xml.XmlElement]$Element,[bool]$UseDarkPalette) {
    if (!$Element) { return '' }
    $elements = @($Element) + @($Element.SelectNodes('.//*'))
    foreach ($node in $elements) {
        if ($node.HasAttribute('font-family')) { $node.SetAttribute('font-family',$font) }
        if ($node.GetAttribute('font-weight') -ceq '700') { $node.SetAttribute('font-weight','600') }
        $originalFill = $node.GetAttribute('fill')
        foreach ($attribute in 'fill','stroke','stop-color') {
            $color = $node.GetAttribute($attribute)
            if ($UseDarkPalette -and $color -ceq '#ffffff' -and $node.LocalName -in 'text','path','line') {
                continue
            }
            if ($UseDarkPalette -and $dark.ContainsKey($color)) { $node.SetAttribute($attribute,$dark[$color]) }
            elseif ($light.ContainsKey($color)) { $node.SetAttribute($attribute,$light[$color]) }
        }
        # 2026-12-29: Render the same data row surfaces as the desktop theme for TR-DESKTOPSTYLE-ARCH-001#ac-theme-row-surfaces.
        if ($UseDarkPalette) {
            switch -CaseSensitive ($node.GetAttribute('data-row-surface')) {
                'normal' { $node.SetAttribute('fill','#272d3b') }
                'alternate' { $node.SetAttribute('fill','#31394a') }
            }
        }
        if ($node.LocalName -ceq 'rect' -and $node.GetAttribute('rx') -in '4','5','6') { $node.SetAttribute('rx','6') }
        if ($node.LocalName -ceq 'rect' -and $originalFill -in '#e0ede4','#fae8e3','#fff3d9') {
            $node.SetAttribute('data-fluent-pattern','InfoBar')
        }
        if ($node.GetAttribute('data-seek-part') -ceq 'thumb') {
            $node.SetAttribute('r','7')
            $node.SetAttribute('stroke-width','2.2')
        }
    }
    $Element.OuterXml
}

function ConvertTo-FluentTitle([int]$Width,[string]$Context,[switch]$Compact) {
    $edge = $Width - 131
    $status = ConvertTo-XmlText $Context
    $contextText = if ($status) {
        '<text x="{0}" y="28" class="chrome-muted" text-anchor="end" font-size="12">{1}</text>' -f ($edge - 12),$status
    }
    $pane = if (!$Compact) { '<use href="#fluent-glyph-pane" x="13" y="13" aria-label="Toggle navigation pane"/>' }
    $offset = if ($Compact) { -32 } else { 0 }
    @"
<g data-fluent-pattern="TitleBar">
  $pane<g transform="translate($offset 0)">$identity</g>
  $contextText<g transform="translate($edge 0)">$caption</g>
</g>
"@
}

function ConvertTo-FluentNavigation([string]$Active,[object[]]$Items) {
    $itemsXml = [Text.StringBuilder]::new()
    foreach ($item in @(
        @{label='Library';glyph='library';y=62}, @{label='Now Playing';glyph='player';y=108},
        @{label='Sync';glyph='sync';y=154}, @{label='Settings';glyph='settings';y=645}
    )) {
        $y = $item.y
        if ($item.label -ceq $Active) {
            $null = $itemsXml.Append(('<rect x="8" y="{0}" width="182" height="40" rx="6" class="nav-selected"/><rect x="8" y="{1}" width="3" height="18" rx="1.5" class="nav-indicator"/>' -f $y,($y+11)))
        }
        $null = $itemsXml.Append(('<use href="#fluent-glyph-{0}" x="21" y="{1}"/><text x="52" y="{2}" font-size="14" class="chrome-text" font-weight="600">{3}</text>' -f
            $item.glyph,($y+10),($y+25),$item.label))
    }
    $y = 221
    if ($Items.Count) { $null = $itemsXml.Append('<path d="M20 202h160" class="chrome-divider"/>') }
    foreach ($item in $Items) {
        $label = ConvertTo-XmlText $item.label
        if ($item.heading) {
            $null = $itemsXml.Append(('<text x="22" y="{0}" class="chrome-muted" font-size="12" font-weight="600">{1}</text>' -f ($y+13),$label))
        }
        else {
            if ($item.selected) {
                $null = $itemsXml.Append(('<rect x="12" y="{0}" width="174" height="29" rx="5" class="nav-subselected"/><rect x="12" y="{1}" width="3" height="15" rx="1.5" class="nav-indicator"/>' -f $y,($y+7)))
            }
            $null = $itemsXml.Append(('<text x="27" y="{0}" class="chrome-text" font-size="13">{1}</text>' -f ($y+19),$label))
        }
        $y += 31
    }
    '<g data-fluent-pattern="NavigationView" aria-label="Workspace navigation">{0}</g>' -f $itemsXml
}

function ConvertTo-WinUIFrame([string]$Path,[string]$Relative,[hashtable]$LibraryStep) {
    $document = [xml](Get-Content -LiteralPath $Path -Raw)
    $root = $document.DocumentElement
    $art = $document.CreateElement('g',$root.NamespaceURI)
    foreach ($layer in $root.ChildNodes) {
        if ($layer -is [Xml.XmlElement] -and $layer.LocalName -cnotin @('title','desc','defs','metadata')) {
            $null = $art.AppendChild($layer.CloneNode($true))
        }
    }
    if (!$art.HasChildNodes) { throw "The source has no artwork: $Relative" }
    $legacyWidth = [int]$root.GetAttribute('width')
    $legacyHeight = [int]$root.GetAttribute('height')
    $screen = $root.GetAttribute('data-screen-id')
    if ($LibraryStep) {
        $stepId = "STB08-$($LibraryStep.number)"
        $root.SetAttribute('data-state-id',"$screen.$stepId")
        $root.SetAttribute('data-step-id',$stepId)
        $root.SelectSingleNode("*[local-name()='title']").InnerText = $LibraryStep.title
    }
    $state = $root.GetAttribute('data-state-id')
    $title = $root.SelectSingleNode("*[local-name()='title']").InnerText
    $textElements = @($art.GetElementsByTagName('text'))
    $rectangles = @($art.GetElementsByTagName('rect'))
    $full = $screen -ceq 'SCR18'
    $workspace = !$full -and @($rectangles | Where-Object {
        $_.GetAttribute('x') -ceq '0' -and $_.GetAttribute('y') -ceq '0' -and
        $_.GetAttribute('width') -eq $legacyWidth -and $_.GetAttribute('height') -ceq '65'
    }).Count -gt 0
    $isDark = $full -or $screen -ceq 'SCR16' -or $Relative -match 'theme-applied|dark-theme|theme-local-override'
    $theme = if ($isDark) { 'dark' } else { 'light' }
    $displayWidth = if ($workspace) { 1200 } else { $legacyWidth }
    $displayHeight = if ($workspace) { 760 } else { $legacyHeight }
    $status = $textElements | Where-Object {
        $x,$y = Get-DrawnPosition $_
        $x -ge 772 -and $y -ge 12 -and $y -lt 48 -and $_.InnerText -notmatch '^[−×—_\s]+$'
    } | Select-Object -First 1 -ExpandProperty InnerText
    $chrome = ''
    $navigation = ''
    $playerMarkup = ''
    if ($workspace) {
        $layout = @{
            width=$legacyWidth;height=$legacyHeight;chromeHeight=65
            hasRail=@($rectangles | Where-Object { $_.GetAttribute('x') -ceq '0' -and $_.GetAttribute('y') -ceq '65' -and $_.GetAttribute('width') -ceq '184' }).Count -gt 0
            hasTabs=@($rectangles | Where-Object { $_.GetAttribute('x') -ceq '0' -and $_.GetAttribute('y') -ceq '65' -and $_.GetAttribute('height') -ceq '49' }).Count -gt 0
            hasPlayer=@($rectangles | Where-Object { $_.GetAttribute('x') -ceq '0' -and $_.GetAttribute('y') -ceq '646' -and $_.GetAttribute('width') -eq $legacyWidth }).Count -gt 0
        }
        $active = $textElements | Where-Object {
            $x,$y = Get-DrawnPosition $_
            $x -ge 200 -and $y -ge 20 -and $y -le 42 -and $_.InnerText -cin @('Library','Now Playing','Sync','Settings') -and $_.GetAttribute('font-weight') -ceq '700'
        } | Select-Object -First 1 -ExpandProperty InnerText
        if (!$active) { $active = if ($layout.hasRail) { 'Library' } else { 'Settings' } }
        $navigationItems = @(
            foreach ($item in $textElements) {
                $gridText = $item.SelectSingleNode("ancestor-or-self::*[@role='table' or @role='grid' or @role='treegrid' or @role='rowgroup' or @role='row' or @role='columnheader' or @role='cell']")
                if ($gridText) { continue }
                $x,$y = Get-DrawnPosition $item
                $inside = ($layout.hasRail -and $x -ge 12 -and $x -lt 171 -and $y -ge 79 -and $y -lt 622) -or
                    ($layout.hasTabs -and $y -ge 85 -and $y -le 104)
                if (!$inside -or $item.GetAttribute('visibility') -ceq 'hidden' -or $item.InnerText -ceq 'LIBRARY') { continue }
                @{label=$item.InnerText;heading=$item.InnerText -cmatch '^[A-Z][A-Z ]{3,}$';selected=$item.GetAttribute('fill') -ceq '#235943'}
            }
        )
        if ($screen -cin @('SCR03','SCR19','SCR29','SCR31')) {
            $category = @{SCR03='Diagnostics';SCR19='Playback';SCR29='Library';SCR31='Notifications'}[$screen]
            $navigationItems = @(
                foreach ($label in 'Library','Playback','Appearance','Notifications','Shortcuts','Plugins','Diagnostics') {
                    @{label=$label;heading=$false;selected=$label -ceq $category}
                }
            )
        }
        $chrome = ConvertTo-FluentTitle $displayWidth $status
        $navigation = ConvertTo-FluentNavigation $active @($navigationItems | Select-Object -First 13)
        $height = if ($layout.hasPlayer) { 644 } else { 690 }
        $navigation += '<rect x="198" y="50" width="988" height="{0}" rx="10" class="chrome-surface" data-fluent-pattern="Page"/>' -f $height
        if ($screen -ceq 'SCR03') { Format-WinUIDiagnosticsToolbar -Artwork $art }
        $body = Select-FrameRegion $art 'body' $layout
        if ($layout.hasRail) {
            $layout.translateX = 18; $layout.translateY = 4; $layout.scaleX = 1.04; $layout.scaleY = 1.04
        }
        else {
            $layout.translateX = 205; $layout.translateY = -29; $layout.scaleX = .88; $layout.scaleY = 1.08
        }
        $operation = "translate($($layout.translateX) $($layout.translateY)) scale($($layout.scaleX) $($layout.scaleY))"
        if ($screen -ceq 'SCR28') {
            $bodyMarkup = ConvertTo-WinUIAppearance -Labels $textElements -Title $title -Theme $theme
        }
        elseif ($screen -ceq 'SCR19') {
            $bodyMarkup = ConvertTo-WinUIPlayback -State $state
        }
        elseif ($screen -ceq 'SCR29') {
            $bodyMarkup = ConvertTo-WinUILibrarySettings -State $state
        }
        elseif ($screen -ceq 'SCR31') {
            $bodyMarkup = ConvertTo-WinUINotifications -State $state
        }
        else {
            Format-FluentDialog $body $layout
            $bodyMarkup = '<g transform="{0}" data-fluent-region="page">{1}</g>' -f $operation,(Format-FramePalette $body $isDark)
        }
        if ($layout.hasPlayer) {
            $controls = Select-FrameRegion $art 'player' $layout
            $playerMarkup = '<g data-fluent-region="transport"><rect x="12" y="704" width="1176" height="44" rx="10" class="chrome-surface"/><g transform="translate(20 58) scale(1.038 1)">{0}</g></g>' -f
                (Format-FramePalette $controls $isDark)
        }
    }
    else {
        if ($full) { $bodyMarkup = Format-FramePalette $art $false }
        else {
            $chrome = ConvertTo-FluentTitle $displayWidth '' -Compact
            $oldLabels = $art.SelectNodes(".//*[local-name()='text'][normalize-space(.)='Beets Man']")
            foreach ($old in $oldLabels) { $null = $old.ParentNode.RemoveChild($old) }
            if ($screen -cin @('SCR01','SCR02')) {
                $legacyMarks = $art.SelectNodes(".//*[local-name()='circle'][@cx<100 and @cy<100]")
                foreach ($mark in $legacyMarks) { $null = $mark.ParentNode.RemoveChild($mark) }
                if ($screen -ceq 'SCR02') {
                    $configPath = $textElements | Where-Object { $_.InnerText -like '*appsettings.json' } | Select-Object -First 1 -ExpandProperty InnerText
                    foreach ($old in @($art.SelectNodes(".//*[@aria-label='Configuration Repair' or starts-with(@fill,'rgba(')]"))) {
                        $null = $old.ParentNode.RemoveChild($old)
                    }
                }
                $bodyMarkup = '<g transform="translate(0 41) scale(1 .94)" data-fluent-region="setup">{0}</g>' -f (Format-FramePalette $art $false)
                if ($screen -ceq 'SCR02') {
                    $bodyMarkup += ConvertTo-WinUIConfigurationRepair -Width $displayWidth -Height $displayHeight -Path $configPath -EditorOpened:($state -ceq 'SCR02.STB11-2')
                }
            }
            else {
                foreach ($label in @($art.GetElementsByTagName('text'))) {
                    $x,$y = Get-DrawnPosition $label
                    if ($y -ge 0 -and $y -lt 42 -and $x -gt ($legacyWidth - 80)) { $null = $label.ParentNode.RemoveChild($label) }
                }
                $bodyMarkup = Format-FramePalette $art $false
            }
        }
    }
    $root.SetAttribute('width',[string]$displayWidth)
    $root.SetAttribute('height',[string]$displayHeight)
    $root.SetAttribute('viewBox',"0 0 $displayWidth $displayHeight")
    $root.SetAttribute('data-design','winui-3')
    $root.SetAttribute('data-theme',$theme)
    $titleText = ConvertTo-XmlText $title
    $definitions = ($root.SelectNodes("*[local-name()='defs']") | ForEach-Object { $_.OuterXml }) -join [Environment]::NewLine
    if ($screen -cin @('SCR02','SCR19','SCR29','SCR31')) { $definitions += $settingActions }
    $root.InnerXml = @"
<title id="title">$titleText</title>
$tokens
$definitions
<g font-family="$font">
<rect width="$displayWidth" height="$displayHeight" fill="url(#mica-$theme)" data-fluent-pattern="Mica"/>
$navigation
$playerMarkup
$bodyMarkup
$chrome
</g>
"@
    if ($root.GetAttribute('data-state-id') -cne $state) { throw "State identity changed: $Relative" }
    $root.OuterXml + [Environment]::NewLine
}

function Set-ReviewFile {
    [CmdletBinding(SupportsShouldProcess)]
    param([string]$Path,[string]$Content)
    if ([IO.File]::Exists($Path) -and [IO.File]::ReadAllText($Path) -ceq $Content) { return }
    $parent = [IO.Path]::GetDirectoryName($Path)
    if (!$PSCmdlet.ShouldProcess($Path,'Publish the WinUI review asset')) { return }
    $null = [IO.Directory]::CreateDirectory($parent)
    [IO.File]::WriteAllText($Path,$Content,[Text.UTF8Encoding]::new($false))
}

$recordedModes = @{
    '11-presentation-chooser'='10-player-presentation-chooser.svg'
    '12-normal-before-reconnect'='01-normal-before-arrival.svg'
    '13-minimum-before-reconnect'='04-minimum-before-arrival.svg'
    '14-bounded-before-reconnect'='05-bounded-before-arrival.svg'
    '15-full-before-reconnect'='06-full-before-arrival.svg'
}

function Format-RecordedMode([string]$Page,[string]$Original) {
    $path = Join-Path $PSScriptRoot "frames/STB21/$Original"
    $frame = [xml](ConvertTo-WinUIFrame $path $Page)
    $root = $frame.DocumentElement
    $step = [IO.Path]::GetFileNameWithoutExtension($Page).Substring(0,2)
    $screen = $root.GetAttribute('data-screen-id')
    $root.SetAttribute('data-state-id',"$screen.STB21-$step")
    $root.SetAttribute('data-storyboard-id','STB21')
    $root.SetAttribute('data-step-id',"STB21-$step")
    $root.OuterXml + [Environment]::NewLine
}

$librarySteps = @{
    'frames/STB08/12-import-defaults-editor.svg' = @{number=12;title='Library Settings — Edit the current host import behavior.'}
    'frames/STB08/13-import-defaults-draft.svg' = @{number=13;title='Library Settings — Keep existing tags is staged. The accepted behavior stays visible.'}
    'frames/STB08/14-import-defaults-saved.svg' = @{number=14;title='Library Settings — The host has accepted Keep existing tags.'}
}
$compactSettingsSteps = @{
    'frames/STB07/09-compact-appearance.svg' = @{Step=9}
    'frames/STB07/10-compact-categories-open.svg' = @{Step=10;MenuOpen=$true}
    'frames/STB07/11-compact-playback-selected.svg' = @{Step=11;Playback=$true}
    'frames/STB07/12-compact-library-paths.svg' = @{Step=12;Library=$true}
}
$generated = [ordered]@{}
foreach ($page in $entries) {
    $filename = [IO.Path]::GetFileNameWithoutExtension($page)
    $outputName = [IO.Path]::ChangeExtension($page,'.svg')
    $path = Join-Path $PSScriptRoot $page
    if ($page.StartsWith('frames/STB21/') -and $recordedModes.ContainsKey($filename)) {
        $generated[$outputName] = Format-RecordedMode $page $recordedModes[$filename]
    }
    elseif ($librarySteps.ContainsKey($page)) {
        $generated[$outputName] = ConvertTo-WinUIFrame (Join-Path $PSScriptRoot 'frames/STB08/01-host-settings.svg') $page $librarySteps[$page]
    }
    elseif ($compactSettingsSteps.ContainsKey($page)) {
        $compactStep = $compactSettingsSteps[$page]
        $generated[$outputName] = ConvertTo-WinUICompactSettings @compactStep
    }
    elseif ([IO.Path]::GetExtension($page) -ceq '.png' -or !(Test-Path -LiteralPath $path -PathType Leaf)) {
        $generated[$outputName] = ConvertTo-WinUIRecordedFrame $page
    }
    else {
        $generated[$outputName] = ConvertTo-WinUIFrame $path $page
    }
}
$generated['SCR56.svg'] = ConvertTo-WinUIRecordedFrame 'SCR56.svg'

foreach ($page in $generated.Keys) { Set-ReviewFile (Join-Path $target $page) $generated[$page] }
"$($generated.Count) WinUI wireframes published."

if ($ResetManifest) {
    $updatedInventory = [regex]::Replace($baseline.Value,$assetPattern,[Text.RegularExpressions.MatchEvaluator]{
        param($asset)
        $page = [IO.Path]::ChangeExtension($asset.Groups['page'].Value,'.svg')
        if (!$generated.Contains($page)) { throw "Missing published frame: $page" }
        "winui/$page"
    })
    if ($updatedInventory -notmatch '(?m)^- `winui/SCR56\.svg`$') {
        $updatedInventory = $updatedInventory -replace '(?m)^- `winui/SCR55\.svg`', ('$0' + [Environment]::NewLine + '- `winui/SCR56.svg`')
    }
    $header = @'
# Beets Man WinUI 3 Asset Review

The screen inventory and storyboards are the WinUI 3 design review. Each frame shows the UI state at that point in the workflow. Choices, retries and return paths appear below their source frames.

Use `.asset-review/winui-feedback.jsonl` for this review. Earlier screenshots and review feedback remain in their original locations.
The [UI coverage inventory](../testing/ui/coverage.md) describes the actions and visible results.
'@
    $updatedManifest = $header + [Environment]::NewLine + [Environment]::NewLine + $updatedInventory
    if ($updatedManifest -cne $manifest -and $PSCmdlet.ShouldProcess($manifestPath,'Activate the WinUI review manifest')) {
        if ([IO.File]::ReadAllText($manifestPath) -cne $manifest) { throw 'The active manifest changed during publication. Retry against the current manifest.' }
        if ($PreviousManifestPath) {
            $backup = [IO.Path]::GetFullPath($PreviousManifestPath)
            $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($backup))
            [IO.File]::Copy($manifestPath,$backup)
            if ((Get-FileHash -LiteralPath $backup).Hash -cne (Get-FileHash -LiteralPath $manifestPath).Hash) {
                throw "The prior manifest backup did not verify: $backup"
            }
        }
        Set-ReviewFile $manifestPath $updatedManifest
    }
}
