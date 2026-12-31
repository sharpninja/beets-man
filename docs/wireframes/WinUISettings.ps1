<# 
.SYNOPSIS
Composes the Settings and Appearance wireframes with shared WinUI-style cards.
2026-11-28: Show pending and accepted preferences for TEST-SETTINGS-002#ac-fluent-settings-desktop.
2026-12-29: Show trailing controls, stretching editors and editable paths for FR-SETTINGS-001#ac-settings-right-control-alignment, ac-settings-text-input-width, ac-settings-path-browse and ac-settings-editable-entries.
#>

function ConvertTo-WinUISettingCard {
    param([int]$Y,[string]$Label,[string]$Details,[string]$Value,[string]$ControlId,[string]$ApplyId,[string]$RestoreId,
        [switch]$CanApply,[switch]$WidePicker,[string]$CancelId,[string]$ApplyLabel,[string]$ChooseId)
    $labelXml = ConvertTo-XmlText $Label
    $detailsXml = ConvertTo-XmlText $Details
    $valueXml = ConvertTo-XmlText $Value
    $right = 912
    $actionWidth = 34
    $actionStep = $actionWidth + 8
    $lastAction = $right - $actionWidth
    $actionCount = @($ApplyId, $RestoreId, $CancelId, $ChooseId).Where({ $_ }).Count
    $pickerWidth = if ($WidePicker) { 264 } else { 226 }
    $pickerX = $right - $actionCount * $actionStep - $pickerWidth
    $valueX = $pickerX + 15
    $apply = if ($ApplyId) {
        $state = if ($CanApply) { 'aria-disabled="false"' } else { 'aria-disabled="true" opacity=".45"' }
        $applyX = if ($RestoreId) { $lastAction - $actionStep } else { $lastAction }
        $actionLabel = if ($ApplyLabel) { ConvertTo-XmlText $ApplyLabel } else { "Apply $labelXml" }
        '<use href="#fluent-setting-apply" x="{0}" y="19" data-control-id="{1}" aria-label="{2}" {3}/>' -f $applyX,$ApplyId,$actionLabel,$state
    }
    $restore = if ($CancelId) {
        '<use href="#fluent-setting-restore" x="{0}" y="19" data-control-id="{1}" aria-label="Cancel edit"/>' -f ($lastAction - $actionStep),$CancelId
    } elseif ($RestoreId) {
        '<use href="#fluent-setting-restore" x="{0}" y="19" data-control-id="{1}" aria-label="Restore {2}"/>' -f $lastAction,$RestoreId,$labelXml
    }
    $choose = if ($ChooseId) {
        '<g transform="translate({0} 19)" data-control-id="{1}" role="button" aria-label="Choose engine"><use href="#fluent-setting-action"/><use href="#fluent-glyph-settings" x="7" y="7"/></g>' -f $lastAction,$ChooseId
    }
    $picker = if ($WidePicker) {
        '<use href="#fluent-setting-wide-combo" x="{0}" y="19"/>' -f $pickerX
    } else {
        '<use href="#fluent-setting-combo" x="{0}" y="19"/>' -f $pickerX
    }
    @"
<g transform="translate(224 $Y)" data-fluent-pattern="SettingsCard">
  <use href="#fluent-setting-card"/>
  <text x="20" y="28" class="chrome-text" font-size="15" font-weight="600">$labelXml</text>
  <text x="20" y="50" class="chrome-muted" font-size="13">$detailsXml</text>
  <g role="combobox" aria-label="$labelXml" data-control-id="$ControlId">
    $picker
    <text x="$valueX" y="40" class="settings-control-text" font-size="14">$valueXml</text>
  </g>
$apply
$restore
$choose
</g>
"@
}

function ConvertTo-WinUIAppearance {
    param([object[]]$Labels,[string]$Title,[string]$Theme,[string]$Density='Normal',[string]$AcceptedDensity='Normal')
    $texts = @($Labels | Where-Object { $_.GetAttribute('visibility') -cne 'hidden' } | ForEach-Object { $_.InnerText })
    $selectedTheme = $texts | Where-Object { $_ -in 'Dark','Follow system','Light' } | Select-Object -First 1
    if (!$selectedTheme) { $selectedTheme = 'Follow system' }
    $sourceLabel = $texts | Where-Object { $_ -match '^(Source|Draft) ·' } | Select-Object -First 1
    if (!$sourceLabel) { $sourceLabel = 'Source · Shared default' }
    $previewState = if ($selectedTheme -eq 'Dark' -or $Title -match 'dark') { 'Dark' } else { 'Follow system' }
    $acceptedTheme = if ($Theme -ceq 'dark') { 'Dark' } else { 'Follow system' }
    $previewFill = if ($previewState -ceq 'Dark') { '#293248' } else { '#e7ecf7' }
    $previewInk = if ($previewState -ceq 'Dark') { '#eff4ff' } else { '#293248' }
    $visualization = $texts | Where-Object { $_ -in 'Spectrum','Waveform' } | Select-Object -First 1
    if (!$visualization) { $visualization = 'Spectrum' }
    $presentation = $texts | Where-Object { $_ -in 'Minimum','Normal','Bounded Visualization','Full Visualization' } | Select-Object -First 1
    if (!$presentation) { $presentation = 'Normal' }
    $previewStatus = if ($Title -match 'preview|draft|pending') { "Preview · $previewState" } else { "Applied · $acceptedTheme" }
    $densityStatus = if ($Density -cne $AcceptedDensity) { "$AcceptedDensity is applied. $Density is ready to apply." } else { "$AcceptedDensity is applied on this desktop." }
    $themeCard = ConvertTo-WinUISettingCard -Y 153 -Label Theme -Details $sourceLabel -Value $selectedTheme -ControlId 'Settings.Appearance.Theme' -ApplyId 'SCR28.C01' -RestoreId 'SCR28.C02' -CanApply:($selectedTheme -cne $acceptedTheme)
    $densityCard = ConvertTo-WinUISettingCard -Y 235 -Label 'UI whitespace' -Details $densityStatus -Value $Density -ControlId 'Settings.Appearance.Whitespace' -ApplyId 'Settings.Appearance.ApplyWhitespace' -CanApply:($Density -cne $AcceptedDensity)
    $presentationCard = ConvertTo-WinUISettingCard -Y 345 -Label 'Startup presentation' -Details 'Takes effect the next time Beets Man opens.' -Value $presentation -ControlId 'Settings.Appearance.StartupPresentation'
    $visualizationCard = ConvertTo-WinUISettingCard -Y 427 -Label 'Default visualization' -Details 'Select the visualization used when playback opens.' -Value $visualization -ControlId 'Settings.Appearance.DefaultVisualization'
    @"
<g data-fluent-pattern="SettingsPage" aria-label="Appearance settings">
  <text x="224" y="80" class="chrome-muted" font-size="13">Settings</text>
  <text x="224" y="119" class="chrome-text" font-size="32" font-weight="600">Appearance</text>
  <text x="224" y="144" class="chrome-text" font-size="14" font-weight="600">Personalization</text>
  $themeCard
  $densityCard
  <text x="224" y="334" class="chrome-text" font-size="14" font-weight="600">Player presentation</text>
  $presentationCard
  $visualizationCard
  <g transform="translate(224 525)" data-fluent-pattern="SettingsCard">
    <use href="#fluent-setting-card"/>
    <rect x="640" y="15" width="272" height="42" rx="6" fill="$previewFill"/>
    <text x="655" y="41" fill="$previewInk" font-size="14">$previewState</text>
    <text x="20" y="28" class="chrome-text" font-size="15" font-weight="600">Theme preview</text>
    <text x="20" y="50" class="chrome-muted" font-size="13">$previewStatus</text>
  </g>
  <g transform="translate(224 611)" data-fluent-pattern="SettingsCard" data-control-id="Settings.Appearance.ReviewReset">
    <use href="#fluent-setting-card" transform="scale(1 .85)"/>
    <text x="20" y="36" class="chrome-text" font-size="15" font-weight="600">Review Appearance reset</text>
    <use href="#fluent-setting-restore" x="878" y="13" aria-label="Review Appearance reset"/>
  </g>
</g>
"@
}

function ConvertTo-WinUIFlagCard {
    param([int]$Y,[string]$Label,[string]$Details,[string]$Source,[string]$ControlId,[switch]$On)
    $labelXml = ConvertTo-XmlText $Label
    $detailsXml = ConvertTo-XmlText $Details
    $sourceXml = ConvertTo-XmlText $Source
    $value = if ($On) { 'On' } else { 'Off' }
    $checked = if ($On) { 'true' } else { 'false' }
    $symbol = 'fluent-setting-switch-' + $value.ToLowerInvariant()
    @"
<g transform="translate(224 $Y)" data-fluent-pattern="SettingsCard">
  <use href="#fluent-setting-card" transform="scale(1 1.17)"/>
  <text x="20" y="26" class="chrome-text" font-size="15" font-weight="600">$labelXml</text>
  <text x="20" y="47" class="chrome-muted" font-size="13">$detailsXml</text>
  <text x="20" y="67" class="chrome-muted" font-size="13">$sourceXml</text>
  <g role="switch" aria-label="$labelXml" aria-checked="$checked" data-control-id="$ControlId">
    <use href="#$symbol" x="844" y="32"/>
    <text x="912" y="47" text-anchor="end" class="chrome-text" font-size="13">$value</text>
  </g>
</g>
"@
}

function ConvertTo-WinUIPlayback {
    param([string]$State)
    $expanded = $State -in 'SCR19.STB05-1','SCR19.STB05-5'
    $cli = $State -ceq 'SCR19.STB05-5'
    $engine = if ($cli) { 'Studio CLI' } else { 'SoundFlow' }
    $resume = ConvertTo-WinUIFlagCard -Y 133 -Label 'Resume playback after restart' -Details 'This desktop only' -Source 'Built-in default' -ControlId 'Settings.Playback.Resume'
    $showEditors = $State -ceq 'SCR19.S0'
    $engineValue = if ($showEditors) { 'SoundFlow · Built-in audio' } else { 'Studio CLI · Stdin/stdout session' }
    $engineY = if ($showEditors) { 475 } else { 229 }
    $engineCard = ConvertTo-WinUISettingCard -Y $engineY -Label 'Playback engine' -Details $engine -Value $engineValue -ControlId 'Cli.EngineChoice' -ChooseId 'SCR19.C01' -WidePicker
    $expanderY = $engineY + 84
    $editors = if ($showEditors) {
        @"
  <g transform="translate(224 229)" data-fluent-pattern="SettingsCard">
    <use href="#fluent-setting-card"/>
    <text x="20" y="42" class="chrome-text" font-size="15" font-weight="600">Loudness target (LUFS)</text>
    <rect x="194" y="19" width="718" height="34" rx="5" class="settings-control" role="textbox" aria-label="Loudness target in LUFS" data-control-id="Settings.Playback.LoudnessTarget"/>
    <text x="209" y="41" class="chrome-text" font-size="14">-20</text>
  </g>
  <g transform="translate(224 311)" data-fluent-pattern="SettingsCard">
    <use href="#fluent-setting-card" transform="scale(1 1.66)"/>
    <text x="20" y="28" class="chrome-text" font-size="15" font-weight="600">Automatic genre EQ</text>
    <g role="switch" aria-label="Automatic genre EQ" aria-checked="false" data-control-id="Settings.Playback.GenreEqEnabled">
      <use href="#fluent-setting-switch-off" x="844" y="14"/>
      <text x="912" y="29" text-anchor="end" class="chrome-text" font-size="13">Off</text>
    </g>
    <rect x="20" y="51" width="628" height="34" rx="5" class="settings-control" role="textbox" aria-label="Genre" data-control-id="Settings.Playback.Genre"/>
    <text x="35" y="73" class="chrome-muted" font-size="14">Genre</text>
    <rect x="656" y="51" width="140" height="34" rx="5" class="settings-control" role="combobox" aria-label="EQ profile" data-control-id="Settings.Playback.GenreProfile"/>
    <use href="#fluent-glyph-rule" x="767" y="58"/>
    <rect x="804" y="51" width="108" height="34" rx="5" class="settings-control" role="button" aria-label="Assign profile" data-control-id="Settings.Playback.AssignGenre"/>
    <text x="858" y="73" text-anchor="middle" class="chrome-text" font-size="13">Assign profile</text>
  </g>
  <g transform="translate(224 434)" aria-label="Playback settings actions">
    <g aria-disabled="true" opacity=".55">
      <rect x="692" width="64" height="32" rx="5" class="settings-control" role="button" aria-label="Apply playback changes" data-control-id="Settings.Playback.ApplyPolicy"/>
      <text x="724" y="21" text-anchor="middle" class="chrome-text" font-size="13">Apply</text>
    </g>
    <rect x="764" width="68" height="32" rx="5" class="settings-control" role="button" aria-label="Cancel" data-control-id="Settings.Playback.CancelPolicy"/>
    <text x="798" y="21" text-anchor="middle" class="chrome-text" font-size="13">Cancel</text>
    <rect x="840" width="72" height="32" rx="5" class="settings-control" role="button" aria-label="Reload playback settings" data-control-id="Settings.Playback.ReloadPolicy"/>
    <text x="876" y="21" text-anchor="middle" class="chrome-text" font-size="13">Reload</text>
  </g>
"@
    }
    $expandedAttr = if ($expanded) { 'true' } else { 'false' }
    $chevron = if ($expanded) { 'translate(906 37) rotate(180)' } else { 'translate(886 17)' }
    $details = if ($expanded) {
        $device = if ($cli) { 'Managed by the CLI profile' } else { 'System default' }
        $crossfade = if ($cli) { 'Unavailable with this engine' } else { '4 seconds' }
        $support = if ($cli) { 'Unavailable' } else { 'Available' }
        @"
  <use href="#fluent-setting-card" transform="translate(0 53) scale(1 3.78)"/>
  <g transform="translate(836 65)" data-control-id="SCR19.C02" aria-label="Edit CLI profile" role="button">
    <use href="#fluent-setting-action"/>
    <use href="#fluent-setting-edit"/>
  </g>
  <g transform="translate(878 65)" data-control-id="Cli.NewProfile" aria-label="New CLI profile" role="button">
    <use href="#fluent-setting-action"/>
    <path d="M10 17h14M17 10v14" fill="none" class="chrome-stroke" stroke-width="2"/>
  </g>
  <text x="20" y="122" class="chrome-text" font-size="14" font-weight="600">Output device</text>
  <text x="20" y="142" class="chrome-muted" font-size="13">$device</text>
  <text x="20" y="166" class="chrome-text" font-size="14" font-weight="600">Automatic crossfade</text>
  <text x="20" y="186" class="chrome-muted" font-size="13">$crossfade</text>
  <text x="20" y="210" class="chrome-text" font-size="14" font-weight="600">Active engine capabilities</text>
  <text x="20" y="233" class="chrome-muted" font-size="13">Transport · Available</text>
  <text x="20" y="253" class="chrome-muted" font-size="13">Seek · Available</text>
  <text x="20" y="273" class="chrome-muted" font-size="13">Volume · $support</text>
  <text x="245" y="233" class="chrome-muted" font-size="13">Dual-deck mixing · $support</text>
  <text x="245" y="253" class="chrome-muted" font-size="13">Master equalizer · $support</text>
  <text x="245" y="273" class="chrome-muted" font-size="13">Visualization telemetry · $support</text>
"@
    }
    @"
<g data-fluent-pattern="SettingsPage" aria-label="Playback settings">
  <text x="224" y="108" class="chrome-text" font-size="30" font-weight="600">Playback</text>
  $resume
$editors
  $engineCard
  <g transform="translate(224 $expanderY)" data-fluent-pattern="SettingsExpander">
    <g role="button" aria-expanded="$expandedAttr" aria-label="Engine details and CLI profiles" data-control-id="Cli.EngineDetails">
      <use href="#fluent-setting-card" transform="scale(1 .74)"/>
      <text x="20" y="32" class="chrome-text" font-size="14">Engine details and CLI profiles</text>
      <use href="#fluent-glyph-rule" transform="$chevron"/>
    </g>
    $details
  </g>
</g>
"@
}

function ConvertTo-WinUINotifications {
    param([string]$State)
    $reset = $State -ceq 'SCR31.STB07-8'
    $syncOn = $State -cne 'SCR31.STB07-6'
    $syncSource = if ($syncOn) { 'Shared default' } else { 'Local override' }
    $playbackSource = if ($reset) { 'Built-in default' } else { 'Local override' }
    $resetDisabled = if ($reset) { 'aria-disabled="true" opacity=".45"' } else { 'aria-disabled="false"' }
    $sync = ConvertTo-WinUIFlagCard -Y 133 -Label 'Sync completed' -Details 'Notify when a transfer finishes' -Source $syncSource -ControlId 'Settings.Notifications.SyncCompleted' -On:$syncOn
    $peer = ConvertTo-WinUIFlagCard -Y 229 -Label 'Peer needs attention' -Details 'Notify when a share or folder fails' -Source 'Built-in default' -ControlId 'Settings.Notifications.PeerNeedsAttention' -On
    $playback = ConvertTo-WinUIFlagCard -Y 325 -Label 'Playback errors' -Details 'Notify when an engine cannot play a track' -Source $playbackSource -ControlId 'Settings.Notifications.PlaybackErrors' -On:$reset
    @"
<g data-fluent-pattern="SettingsPage" aria-label="Notification settings">
  <text x="224" y="108" class="chrome-text" font-size="30" font-weight="600">Notifications</text>
  $sync
  $peer
  $playback
  <use href="#fluent-setting-restore" x="1060" y="422" data-control-id="SCR31.C02" aria-label="Review reset of notification overrides" $resetDisabled/>
  <use href="#fluent-setting-apply" x="1102" y="422" data-control-id="SCR31.C01" aria-label="Apply notification settings" aria-disabled="true" opacity=".45"/>
</g>
"@
}

function ConvertTo-WinUINativePathCard {
    param([int]$X,[int]$Y,[int]$Width,[int]$Inset)
    $right = $Width - $Inset
    $browseWidth = 80
    $browseX = $right - $browseWidth
    $browseTextX = $browseX + $browseWidth / 2
    $inputWidth = $browseX - $Inset - 8
    $valueX = $Inset + 12
    $reviewX = $right - 138
    $reviewTextX = $reviewX + 69
    $rows = foreach ($field in @(
        @{Label='Configuration'; Id='Configuration'; Value='beets.yaml'; Browse='Choose configuration file'; Type='file'; Y=38}
        @{Label='Native catalog'; Id='Catalog'; Value='library.db'; Browse='Choose catalog file'; Type='file'; Y=94}
        @{Label='Music root'; Id='Music'; Value='Music'; Browse='Choose music folder'; Type='folder'; Y=150}
    )) {
        $fieldId = 'Settings.Library.NativeSetup.' + $field.Id
        $browseId = 'Settings.Library.NativeSetup.Choose' + $field.Id
        @"
  <g transform="translate(0 $($field.Y))">
    <text x="$Inset" y="13" class="chrome-text" font-size="13">$($field.Label)</text>
    <rect x="$Inset" y="19" width="$inputWidth" height="32" rx="5" class="settings-control" role="textbox" aria-label="$($field.Label)" data-control-id="$fieldId"/>
    <text x="$valueX" y="40" class="chrome-text" font-size="13">$($field.Value)</text>
    <rect x="$browseX" y="19" width="$browseWidth" height="32" rx="5" class="settings-control" role="button" aria-label="$($field.Browse)" data-control-id="$browseId" data-picker="$($field.Type)"/>
    <text x="$browseTextX" y="40" text-anchor="middle" class="chrome-text" font-size="13">Browse…</text>
  </g>
"@
    }
    @"
<g transform="translate($X $Y)" data-fluent-pattern="SettingsCard" aria-label="Native library setup">
  <rect width="$Width" height="257" rx="8" class="settings-card"/>
  <text x="$Inset" y="27" class="chrome-text" font-size="15" font-weight="600">Native library setup</text>
  $($rows -join [Environment]::NewLine)
  <rect x="$reviewX" y="213" width="138" height="32" rx="5" class="settings-control" role="button" aria-label="Review locations" data-control-id="Settings.Library.NativeSetup.Selection.Preview"/>
  <text x="$reviewTextX" y="234" text-anchor="middle" class="chrome-text" font-size="13">Review locations</text>
</g>
"@
}

function ConvertTo-WinUILibrarySettings {
    param([string]$State)
    $behavior = if ($State -ceq 'SCR29.STB08-14') { 'Keep existing tags' } else { 'Review suggested matches' }
    $editing = $State -in 'SCR29.STB08-12','SCR29.STB08-13'
    $showSetup = $State -ceq 'SCR29.S0'
    $paths = if ($showSetup) { ConvertTo-WinUINativePathCard -X 224 -Y 132 -Width 932 -Inset 20 }
    $hostY = if ($showSetup) { 420 } else { 136 }
    $behaviorY = $hostY + 14
    $editorY = $behaviorY + 83
    $configurationY = if ($editing) { $editorY + 83 } else { $editorY }
    $editor = if ($editing) {
        $changed = $State -ceq 'SCR29.STB08-13'
        $choice = if ($changed) { 'Keep existing tags' } else { $behavior }
        ConvertTo-WinUISettingCard -Y $editorY -Label 'Edit import behavior' -Value $choice -ControlId 'Settings.Library.BehaviorChoice' -ApplyId 'Settings.Library.SaveImportDefaults' -ApplyLabel 'Save import defaults' -CancelId 'Settings.Library.CancelImportDefaults' -CanApply:$changed
    }
    @"
<g data-fluent-pattern="SettingsPage" aria-label="Library settings">
  <text x="224" y="108" class="chrome-text" font-size="30" font-weight="600">Library settings</text>
$paths
  <text x="224" y="$hostY" class="chrome-text" font-size="15" font-weight="600">Host import</text>
  <g transform="translate(224 $behaviorY)" data-fluent-pattern="SettingsCard">
    <use href="#fluent-setting-card"/>
    <text x="20" y="28" class="chrome-text" font-size="15" font-weight="600">Import behavior</text>
    <text x="20" y="50" class="chrome-muted" font-size="13" data-control-id="Settings.Library.ImportBehavior">$behavior</text>
    <g transform="translate(878 19)" role="button" aria-label="Edit import defaults" data-control-id="SCR29.C02">
      <use href="#fluent-setting-action"/>
      <use href="#fluent-setting-edit"/>
    </g>
  </g>
$editor
  <g transform="translate(224 $configurationY)" data-fluent-pattern="SettingsCard">
    <use href="#fluent-setting-card"/>
    <text x="20" y="28" class="chrome-text" font-size="15" font-weight="600">Host beets configuration</text>
    <text x="20" y="50" class="chrome-muted" font-size="13">/srv/beets/config.yaml</text>
    <g transform="translate(878 19)" role="button" aria-label="View configuration" data-control-id="SCR29.C01">
      <use href="#fluent-setting-action"/>
      <use href="#fluent-setting-file"/>
    </g>
  </g>
</g>
"@
}

function Format-WinUIDiagnosticsToolbar {
    param([Xml.XmlElement]$Artwork)
    $filter = $Artwork.SelectSingleNode(".//*[local-name()='rect' and @x='288' and @y='228']")
    $clear = $Artwork.SelectSingleNode(".//*[@data-control-id='SCR03.C02']")
    $open = $Artwork.SelectSingleNode(".//*[@data-control-id='SCR03.C01']")
    if (!$filter -or !$clear -or !$open) { throw 'The Diagnostics toolbar is missing an authored control.' }
    $filter.SetAttribute('width', '704')
    $filter.SetAttribute('role', 'textbox')
    $filter.SetAttribute('aria-label', 'Search by correlation ID')
    $filter.SetAttribute('data-control-id', 'Diagnostics.Correlation')
    foreach ($entry in @(@{Label=$clear;X=1002},@{Label=$open;X=1048})) {
        $background = $entry.Label.SelectSingleNode("preceding-sibling::*[1][local-name()='rect']")
        $icon = $entry.Label.SelectSingleNode("following-sibling::*[1][local-name()='g']")
        if (!$background -or !$icon) { throw 'The Diagnostics action artwork is incomplete.' }
        $background.SetAttribute('x', [string]$entry.X)
        $background.SetAttribute('width', '36')
        $entry.Label.SetAttribute('x', [string]($entry.X + 18))
        $icon.SetAttribute('transform', "translate($($entry.X + 9) 235.5) scale(0.75)")
    }
}

function ConvertTo-WinUICompactSettings {
    param([int]$Step,[switch]$MenuOpen,[switch]$Playback,[switch]$Library)
    $screen = if ($Library) { 'SCR29' } elseif ($Playback) { 'SCR19' } else { 'SCR28' }
    $page = if ($Library) { 'Library settings' } elseif ($Playback) { 'Playback' } else { 'Appearance' }
    $title = if ($Library) { 'Editable library paths and their browse actions in compact Settings.' }
        elseif ($Playback) { 'Playback remains selected when the compact category list closes.' }
        elseif ($MenuOpen) { 'The compact Settings category list is open.' }
        else { 'Appearance is selected in compact Settings.' }
    $expanded = $MenuOpen.ToString().ToLowerInvariant()
    $categoryFill = if ($MenuOpen) { 'settings-primary' } else { 'settings-control' }
    $categoryText = if ($MenuOpen) { 'settings-primary-text' } else { 'chrome-text' }
    $categories = if ($MenuOpen) {
        @"
<g aria-label="Settings categories" clip-path="url(#compact-categories)">
  <rect x="8" y="247" width="142" height="31" rx="5" class="nav-subselected"/>
  <rect x="8" y="247" width="3" height="31" rx="1.5" class="nav-indicator"/>
  <text x="21" y="198" class="chrome-text" font-size="13">Library</text>
  <text x="21" y="232" class="chrome-text" font-size="13" data-control-id="Settings.Playback">Playback</text>
  <text x="21" y="267" class="chrome-text" font-size="13">Appearance</text>
  <text x="21" y="302" class="chrome-text" font-size="13">Notifications</text>
  <text x="21" y="337" class="chrome-text" font-size="13">Shortcuts</text>
  <text x="21" y="372" class="chrome-text" font-size="13">Plugins</text>
  <text x="21" y="407" class="chrome-text" font-size="13">Diagnostics</text>
  <path d="M147 193v113" class="chrome-stroke" fill="none"/>
</g>
"@
    }
    $body = if ($Library) {
        ConvertTo-WinUINativePathCard -X 180 -Y 112 -Width 496 -Inset 17
    } elseif ($Playback) {
        @"
<g data-fluent-pattern="SettingsCard">
  <rect x="180" y="116" width="496" height="117" rx="8" class="settings-card"/>
  <text x="197" y="142" class="chrome-text" font-size="15" font-weight="600">Resume playback after restart</text>
  <text x="197" y="163" class="chrome-muted" font-size="13">This desktop only</text>
  <text x="197" y="184" class="chrome-muted" font-size="13">Built-in default</text>
  <g role="switch" aria-label="Resume playback after restart" aria-checked="false" data-control-id="Settings.Playback.Resume">
    <use href="#fluent-setting-switch-off" x="591" y="195"/>
    <text x="659" y="210" text-anchor="end" class="chrome-text" font-size="13">Off</text>
  </g>
</g>
<g data-fluent-pattern="SettingsCard">
  <rect x="180" y="243" width="496" height="79" rx="8" class="settings-card"/>
  <text x="197" y="267" class="chrome-text" font-size="15" font-weight="600">Loudness target (LUFS)</text>
  <rect x="197" y="276" width="462" height="34" rx="5" class="settings-control" role="textbox" aria-label="Loudness target in LUFS" data-control-id="Settings.Playback.LoudnessTarget"/>
  <text x="209" y="298" class="chrome-text" font-size="13">-20</text>
</g>
<g data-fluent-pattern="SettingsCard">
  <rect x="180" y="331" width="496" height="72" rx="8" class="settings-card"/>
  <text x="197" y="353" class="chrome-text" font-size="15" font-weight="600">Playback engine</text>
  <g role="combobox" aria-label="Playback engine" data-control-id="Cli.EngineChoice">
    <use href="#fluent-setting-wide-combo" x="353" y="357"/>
    <text x="365" y="379" class="chrome-text" font-size="13">SoundFlow · Built-in audio</text>
  </g>
  <g transform="translate(625 357)" role="button" aria-label="Choose engine" data-control-id="SCR19.C01">
    <use href="#fluent-setting-action"/>
    <use href="#fluent-glyph-settings" x="7" y="7"/>
  </g>
</g>
<g role="button" aria-expanded="false" aria-label="Engine details and CLI profiles" data-control-id="Cli.EngineDetails">
  <rect x="180" y="413" width="496" height="43" rx="6" class="settings-control"/>
  <text x="197" y="439" class="chrome-text" font-size="13">Engine details and CLI profiles</text>
  <use href="#fluent-glyph-rule" x="639" y="423"/>
</g>
"@
    } else {
        @"
<text x="180" y="130" class="chrome-text" font-size="15" font-weight="600">Personalization</text>
<g data-fluent-pattern="SettingsCard">
  <rect x="180" y="144" width="496" height="118" rx="8" class="settings-card"/>
  <text x="197" y="170" class="chrome-text" font-size="15" font-weight="600">Theme</text>
  <text x="197" y="191" class="chrome-muted" font-size="13">Built-in default</text>
  <text x="197" y="212" class="chrome-text" font-size="13">Applied theme  Follow system</text>
  <use href="#fluent-setting-combo" x="349" y="217" data-control-id="Settings.Appearance.Theme"/>
  <text x="361" y="239" class="chrome-text" font-size="13">Follow system</text>
  <use href="#fluent-setting-apply" x="583" y="217" data-control-id="SCR28.C01" aria-disabled="true" opacity=".45"/>
  <use href="#fluent-setting-restore" x="625" y="217" data-control-id="SCR28.C02" aria-disabled="true" opacity=".45"/>
</g>
<g data-fluent-pattern="SettingsCard">
  <rect x="180" y="272" width="496" height="97" rx="8" class="settings-card"/>
  <text x="197" y="298" class="chrome-text" font-size="15" font-weight="600">UI whitespace</text>
  <text x="197" y="319" class="chrome-muted" font-size="13">Normal is applied on this desktop.</text>
  <use href="#fluent-setting-combo" x="391" y="324" data-control-id="Settings.Appearance.Whitespace"/>
  <text x="403" y="346" class="chrome-text" font-size="13">Normal</text>
  <use href="#fluent-setting-apply" x="625" y="324" data-control-id="Settings.Appearance.ApplyWhitespace" aria-disabled="true" opacity=".45"/>
</g>
<rect x="180" y="379" width="496" height="72" rx="8" class="settings-card"/>
"@
    }
    $chrome = ConvertTo-FluentTitle 700 ''
    @"
<svg xmlns="http://www.w3.org/2000/svg" width="700" height="528" viewBox="0 0 700 528" role="img" aria-labelledby="title" data-design="winui-3" data-theme="dark" data-screen-id="$screen" data-state-id="$screen.STB07-$Step" data-storyboard-id="STB07" data-step-id="STB07-$Step">
  <title id="title">$title</title>
  $tokens
  $settingActions
  <defs>
    <clipPath id="compact-categories"><rect x="8" y="181" width="142" height="175"/></clipPath>
    <clipPath id="compact-settings-page"><rect x="175" y="66" width="504" height="328"/></clipPath>
  </defs>
  <g font-family="$font">
    <rect width="700" height="528" fill="url(#mica-dark)"/>
    $chrome
    <g transform="translate(0 48)">
      <rect x="158" y="5" width="534" height="406" rx="8" class="chrome-surface"/>
      <g aria-label="Workspace navigation" data-fluent-pattern="NavigationView">
        <use href="#fluent-glyph-library" x="20" y="17"/><text x="48" y="32" class="chrome-text" font-size="13" font-weight="600">Library</text>
        <use href="#fluent-glyph-player" x="20" y="60"/><text x="48" y="75" class="chrome-text" font-size="13" font-weight="600">Now Playing</text>
        <g opacity=".45" aria-disabled="true"><use href="#fluent-glyph-sync" x="20" y="103"/><text x="48" y="118" class="chrome-text" font-size="13">Sync</text></g>
        <g role="button" aria-expanded="$expanded" aria-label="Settings categories" data-control-id="Settings.Categories">
          <rect x="8" y="144" width="142" height="30" rx="5" class="$categoryFill"/>
          <text x="17" y="164" class="$categoryText" font-size="13">Settings categories</text>
        </g>
$categories
        <rect x="8" y="367" width="142" height="40" rx="5" class="nav-selected"/><rect x="8" y="367" width="3" height="40" rx="1.5" class="nav-indicator"/>
        <use href="#fluent-glyph-settings" x="19" y="377"/><text x="48" y="392" class="chrome-text" font-size="13" font-weight="600">Settings</text>
      </g>
      <rect x="180" y="23" width="61" height="29" rx="5" class="settings-control"/>
      <text x="188" y="42" class="chrome-text" font-size="13">Library</text>
      <g clip-path="url(#compact-settings-page)" data-fluent-pattern="SettingsPage" aria-label="$page">
        <text x="180" y="93" class="chrome-text" font-size="29" font-weight="600">$page</text>
        $body
        <path d="M674 82v208" class="chrome-stroke" fill="none" opacity=".65"/>
      </g>
      <path d="M0 416h700" class="chrome-divider"/>
      <text x="16" y="453" class="chrome-text" font-size="13" font-weight="600">No track selected</text>
      <g transform="translate(234 429)" opacity=".45" aria-disabled="true">
        <use href="#fluent-setting-action"/>
        <path d="m24 9-12 8 12 8zM10 9v16" class="chrome-stroke" fill="none"/>
        <use href="#fluent-setting-action" x="52"/>
        <path d="m63 9 12 8-12 8z" class="chrome-stroke" fill="none"/>
        <use href="#fluent-setting-action" x="104"/>
        <path d="m113 9 12 8-12 8zM127 9v16" class="chrome-stroke" fill="none"/>
        <text x="173" y="21" class="chrome-text" font-size="13">0:00</text>
        <path d="M218 17h190" class="chrome-stroke" fill="none"/><circle cx="218" cy="17" r="8" class="chrome-text"/>
      </g>
    </g>
  </g>
</svg>
"@
}
