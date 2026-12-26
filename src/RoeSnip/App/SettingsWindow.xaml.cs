using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using RoeSnip.Core.Diagnostics;
using RoeSnip.Core.Sharing;
using RoeSnip.Core.Updates;
using RoeSnip.Interop;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using ComboBox = System.Windows.Controls.ComboBox;
using ComboBoxItem = System.Windows.Controls.ComboBoxItem;

namespace RoeSnip.App;

/// <summary>Minimal WPF settings window (docs/architecture.md): binds every
/// <see cref="RoeSnipSettings"/> field, saves via <see cref="SettingsStore.Save(RoeSnipSettings)"/>,
/// and hands the updated settings back to the caller (TrayApp) via <c>onSaved</c> so it can
/// re-register the hotkey.</summary>
public partial class SettingsWindow : Window
{
    private readonly RoeSnipSettings _original;
    private readonly Action<RoeSnipSettings> _onSaved;

    /// <summary>Sharing/* subsystem: ShareProvidersWindow self-persists (SettingsStore.Save) the
    /// moment a provider is added/edited/removed - same "writes immediately" precedent this window
    /// already sets for the elevated-startup toggle above (ToggleElevatedStartup) - rather than
    /// waiting for THIS window's own Save button. _current tracks that so SaveButton_Click bases its
    /// own `with` update off the latest on-disk ShareProviders/DefaultShareProviderId instead of the
    /// possibly-stale _original snapshot captured when this window was opened; every other field
    /// still only takes effect on Save exactly as before.</summary>
    private RoeSnipSettings _current;

    private sealed record ShareProviderComboItem(string Id, string Name);

    private sealed record UpdateFrequencyComboItem(string Tag, string Label)
    {
        public override string ToString() => Label; // ComboBox with no DisplayMemberPath shows ToString()
    }

    // Bugs 2 & 5: the global hotkey and this window's own key-capture compete for the same
    // keystroke (RegisterHotKey has first claim - a registered combo never reaches a focused
    // window's WM_KEYDOWN/WM_KEYUP at all). TrayApp supplies these so the global hotkey can be
    // suspended for the (brief) duration of an actual capture - fixing bug 2, where re-binding
    // PrintScreen never worked because the OS was still delivering it as WM_HOTKEY instead of a
    // key event - while staying registered the rest of the time this window is open, so the
    // hotkey still triggers a snip with Settings open (bug 5). See ChangeHotkeyButton_Click,
    // CommitCapturedKey and the Closed handler below for where each is invoked.
    private readonly Action _suspendGlobalHotkey;
    private readonly Action _resumeGlobalHotkey;

    /// <summary>Which key box the next keystroke goes to: the global capture hotkey, or one of the
    /// overlay's two rebindable shortcuts.</summary>
    private enum KeyCaptureTarget { None, Hotkey, CopyShortcut, UploadShortcut }

    private KeyCaptureTarget _capturing;
    private uint _pendingModifiers;
    private uint _pendingVirtualKey;
    private uint _pendingCopyModifiers;
    private uint _pendingCopyVirtualKey;
    private uint _pendingUploadModifiers;
    private uint _pendingUploadVirtualKey;

    // Guards RunElevatedCheckBox.IsChecked assignments that must NOT re-enter
    // RunElevatedCheckBox_Checked/Unchecked (initial load, and reconciling the checkbox back to
    // the real task state after a toggle).
    private bool _loadingElevationState;

    public SettingsWindow(
        RoeSnipSettings settings,
        Action<RoeSnipSettings> onSaved,
        Action suspendGlobalHotkey,
        Action resumeGlobalHotkey)
    {
        InitializeComponent();
        DarkTitleBar.Apply(this);

        // The window is SizeToContent=Height, so it wants to be exactly as tall as its content and
        // the ScrollViewer inside only has to do anything on a short screen. Clamping to the work
        // area (not a hardcoded pixel cap) is what keeps that promise on both a 1440p desktop, where
        // every section including Sharing is visible without scrolling, and a small laptop, where
        // the window stops at the taskbar and the scrollbar takes over.
        MaxHeight = Math.Max(480, SystemParameters.WorkArea.Height - 80);

        _original = settings;
        _current = settings;
        _onSaved = onSaved;
        _suspendGlobalHotkey = suspendGlobalHotkey;
        _resumeGlobalHotkey = resumeGlobalHotkey;
        _pendingModifiers = settings.HotkeyModifiers;
        _pendingVirtualKey = settings.HotkeyVirtualKey;
        _pendingCopyModifiers = settings.CopyShortcutModifiers;
        _pendingCopyVirtualKey = settings.CopyShortcutVirtualKey;
        _pendingUploadModifiers = settings.UploadShortcutModifiers;
        _pendingUploadVirtualKey = settings.UploadShortcutVirtualKey;

        LoadFromSettings();

        // Bug 5 safety net: however this window closes (Save, Cancel, titlebar X, or mid-capture),
        // make sure the global hotkey ends up registered again. Save's onSaved callback already
        // re-registers with the newly-saved settings before Close() runs, so by the time this
        // fires _resumeGlobalHotkey is a harmless, idempotent re-registration of the same (already
        // correct) hotkey; on Cancel/X it is what restores the hotkey that ChangeHotkeyButton_Click
        // suspended.
        Closed += (_, _) => _resumeGlobalHotkey();
    }

    // ---------- Recording section (RoeSnip.Core.Recording.RecordingOptions) ----------

    /// <summary>Scrolls the Recording section into view (the recording panel's "More options").</summary>
    public void ShowRecordingSection() =>
        Dispatcher.BeginInvoke(new Action(() => RecordingHeader.BringIntoView()),
            System.Windows.Threading.DispatcherPriority.Loaded);

    private static void SelectTag(ComboBox combo, string tag, string label)
    {
        foreach (ComboBoxItem item in combo.Items)
        {
            if ((string)item.Tag == tag)
            {
                combo.SelectedItem = item;
                return;
            }
        }
        // A hand-edited value outside the list stays selectable (and is saved back unchanged).
        var extra = new ComboBoxItem { Tag = tag, Content = label };
        combo.Items.Add(extra);
        combo.SelectedItem = extra;
    }

    private static string Tag(ComboBox combo, string fallback) =>
        (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? fallback;

    private static int TagInt(ComboBox combo, int fallback) =>
        int.TryParse(Tag(combo, ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : fallback;

    private void LoadRecordingSection(RoeSnipSettings s)
    {
        var o = RoeSnip.Core.Recording.RecordingOptions.FromSettings(s);
        SelectTag(RecRateControlCombo, o.RateControl.ToString(), o.RateControl.ToString());
        RecQualitySlider.Value = o.Quality;
        RecBitrateBox.Text = (o.BitrateKbps / 1000.0).ToString("0.##", CultureInfo.InvariantCulture);
        SelectTag(RecEncoderCombo, o.Encoder.ToString(), o.Encoder.ToString());
        RecKeyframeBox.Text = o.KeyframeSeconds.ToString("0.##", CultureInfo.InvariantCulture);
        SelectTag(RecAudioCombo, o.AudioBitrateKbps.ToString(CultureInfo.InvariantCulture), $"{o.AudioBitrateKbps} kbps");
        SelectTag(RecScaleCombo, o.ScalePercent.ToString(CultureInfo.InvariantCulture), $"{o.ScalePercent}%");
        RecShowCursorCheck.IsChecked = o.ShowCursor;
        RecSmoothMotionCheck.IsChecked = o.SmoothMotion;
        SelectTag(RecCountdownCombo, o.CountdownSeconds.ToString(CultureInfo.InvariantCulture), $"{o.CountdownSeconds} s");
        SelectTag(RecMaxDurationCombo, o.MaxDurationSeconds.ToString(CultureInfo.InvariantCulture), $"{o.MaxDurationSeconds} s");
        SelectTag(RecGifColorsCombo, o.GifColors.ToString(CultureInfo.InvariantCulture), o.GifColors.ToString(CultureInfo.InvariantCulture));
        SelectTag(RecGifDitherCombo, o.GifDither?.ToString() ?? "Auto", o.GifDither?.ToString() ?? "Auto");
        RecGifStrengthSlider.Value = o.GifDitherStrength;
        SelectTag(RecGifLoopCombo, o.GifLoopCount.ToString(CultureInfo.InvariantCulture), $"Repeat {o.GifLoopCount} times");
        UpdateRecordingEnabledState();
    }

    private RoeSnipSettings ApplyRecordingFields(RoeSnipSettings s)
    {
        double bitrateMbps = double.TryParse(RecBitrateBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double b)
            ? b : s.RecBitrateKbps / 1000.0;
        double keyframe = double.TryParse(RecKeyframeBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double k)
            ? k : s.RecKeyframeSeconds;
        return s with
        {
            RecRateControl = Tag(RecRateControlCombo, s.RecRateControl),
            RecQuality = (int)RecQualitySlider.Value,
            RecBitrateKbps = (int)Math.Round(bitrateMbps * 1000),
            RecEncoder = Tag(RecEncoderCombo, s.RecEncoder),
            RecKeyframeSeconds = keyframe,
            RecAudioBitrateKbps = TagInt(RecAudioCombo, s.RecAudioBitrateKbps),
            RecScalePercent = TagInt(RecScaleCombo, s.RecScalePercent),
            RecShowCursor = RecShowCursorCheck.IsChecked != false,
            RecSmoothMotion = RecSmoothMotionCheck.IsChecked != false,
            RecCountdownSeconds = TagInt(RecCountdownCombo, s.RecCountdownSeconds),
            RecMaxDurationSeconds = TagInt(RecMaxDurationCombo, s.RecMaxDurationSeconds),
            RecGifColors = TagInt(RecGifColorsCombo, s.RecGifColors),
            RecGifDither = Tag(RecGifDitherCombo, s.RecGifDither),
            RecGifDitherStrength = (int)RecGifStrengthSlider.Value,
            RecGifLoopCount = TagInt(RecGifLoopCombo, s.RecGifLoopCount),
        };
    }

    private void UpdateRecordingEnabledState()
    {
        string mode = Tag(RecRateControlCombo, "Auto");
        RecQualitySlider.IsEnabled = mode == "ConstantQuality";
        RecBitrateBox.IsEnabled = mode == "Bitrate";
    }

    private void RecRateControlCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateRecordingEnabledState();

    private void RecQualitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) =>
        RecQualityValue.Text = ((int)e.NewValue).ToString(CultureInfo.InvariantCulture);

    private void RecGifStrengthSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) =>
        RecGifStrengthValue.Text = ((int)e.NewValue) + "%";

    private void LoadFromSettings()
    {
        HotkeyDisplay.Text = DescribeHotkey(_pendingModifiers, _pendingVirtualKey);
        RefreshShortcutDisplays();
        TakeOverPrintScreenCheckBox.IsChecked = _original.TakeOverSystemPrintScreen;
        SaveDirectoryBox.Text = _original.SaveDirectory;
        AutoSaveHdrCheckBox.IsChecked = _original.AutoSaveHdrCopy;
        CopyOnSelectCheckBox.IsChecked = _original.CopyOnSelect;
        ColorPickerCheckBox.IsChecked = _original.ColorPickerEnabled;
        KneeOverrideBox.Text = _original.ToneMapKneeOverride?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        PeakOverrideBox.Text = _original.ToneMapPeakOverride?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        LoadRecordingSection(SettingsStore.Load()); // fresh: the recording panel / automation may have changed them

        bool elevatedTaskInstalled;
        try
        {
            elevatedTaskInstalled = ElevationManager.IsElevatedTaskInstalled();
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: could not read elevated-startup task state: {ex.Message}");
            elevatedTaskInstalled = false;
        }

        try
        {
            // Bug 6: "Start with Windows" represents "starts at login by ANY mechanism", not just
            // the Run key. When the elevated task is installed its own onlogon trigger is what
            // starts RoeSnip at login (the Run key is deliberately kept cleared - see
            // StartupManager's doc comment), so reading the Run key alone made this box falsely
            // uncheck itself on every reopen while the task owned startup.
            RunAtStartupCheckBox.IsChecked = StartupManager.IsRunAtStartupEnabled() || elevatedTaskInstalled;
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: could not read run-at-startup state: {ex.Message}");
            RunAtStartupCheckBox.IsChecked = _original.RunAtStartup || elevatedTaskInstalled;
        }

        ApplyRunAtStartupLockState(elevatedTaskInstalled);

        _loadingElevationState = true;
        try
        {
            RunElevatedCheckBox.IsChecked = elevatedTaskInstalled;
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: could not read elevated-startup task state: {ex.Message}");
            RunElevatedCheckBox.IsChecked = false;
        }
        finally
        {
            _loadingElevationState = false;
        }

        RefreshElevationStatusText();

        LoadUpdateFrequency();

        RefreshShareProvidersUi();
    }

    /// <summary>Populates the frequency combo from <see cref="UpdateCheckFrequencies.UiChoices"/> and
    /// selects the item matching the PARSED (not raw) current setting: running the same fail-safe
    /// Parse the loop itself uses means garbage in settings.json, or the hidden EveryMinute dev value
    /// (deliberately excluded from UiChoices - see that field's own doc comment), both land on
    /// Hourly here rather than throwing or leaving nothing selected. Saving from this window then
    /// rewrites EveryMinute to Hourly - acceptable, since EveryMinute is never reachable through the
    /// UI in the first place. Deferred-save like the checkboxes above: no SelectionChanged handler,
    /// read back in SaveButton_Click.
    ///
    /// The no-match fallback below selects the Hourly item explicitly - NOT UiChoices[0]
    /// (StartupOnly). UiChoices[0] would silently turn Save into "disable periodic checking" for
    /// exactly the EveryMinute/undefined-value cases this method's own doc comment above says land
    /// on Hourly.</summary>
    private void LoadUpdateFrequency()
    {
        UpdateFrequencyCombo.Items.Clear();
        UpdateCheckFrequency current = UpdateCheckFrequencies.Parse(_original.UpdateCheckFrequency);
        UpdateFrequencyComboItem? selected = null;
        UpdateFrequencyComboItem? hourly = null;
        foreach (UpdateCheckFrequency choice in UpdateCheckFrequencies.UiChoices)
        {
            var item = new UpdateFrequencyComboItem(choice.ToString(), UpdateCheckFrequencies.DisplayLabel(choice));
            UpdateFrequencyCombo.Items.Add(item);
            if (choice == current)
            {
                selected = item;
            }
            if (choice == UpdateCheckFrequency.Hourly)
            {
                hourly = item;
            }
        }
        UpdateFrequencyCombo.SelectedItem = selected ?? hourly ?? UpdateFrequencyCombo.Items[0];

        // A portable/dev launch (UpdateManager.IsInstalled false) never runs the update loop at all
        // (see RunInstance's IsInstalled guard) - the combo still saves a value for whenever this
        // copy might get installed later, but a hint makes clear why nothing is actually happening
        // today instead of leaving the user to wonder why updates "don't work".
        bool installed;
        try
        {
            installed = UpdateManager.IsInstalled;
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: could not read install state for the update-frequency hint: {ex.Message}");
            installed = true; // fail toward showing no hint rather than a possibly-wrong one
        }

        if (!installed)
        {
            UpdateFrequencyHintText.Text =
                "This portable copy never checks for updates. Use Install RoeSnip in the tray menu to turn updates on.";
            UpdateFrequencyHintText.Visibility = Visibility.Visible;
        }
        else
        {
            UpdateFrequencyHintText.Text = string.Empty;
            UpdateFrequencyHintText.Visibility = Visibility.Collapsed;
        }
    }

    // ---------- Sharing/* subsystem ----------

    /// <summary>Guards DefaultShareProviderCombo.SelectedItem assignments below from re-entering
    /// DefaultShareProviderCombo_SelectionChanged - same guard shape as _loadingElevationState above.</summary>
    private bool _loadingShareProviders;

    private void RefreshShareProvidersUi()
    {
        _loadingShareProviders = true;
        try
        {
            DefaultShareProviderCombo.Items.Clear();

            var enabledProviders = ShareManager.EffectiveConfigs(_current.ShareProviders)
                .Where(c => c.Enabled)
                .ToList();

            if (enabledProviders.Count == 0)
            {
                DefaultShareProviderCombo.Items.Add(new ShareProviderComboItem("", "No provider configured yet"));
                DefaultShareProviderCombo.SelectedIndex = 0;
                DefaultShareProviderCombo.IsEnabled = false;
                return;
            }

            DefaultShareProviderCombo.IsEnabled = true;
            ShareProviderComboItem? selected = null;
            foreach (var config in enabledProviders)
            {
                var item = new ShareProviderComboItem(
                    config.Id,
                    string.IsNullOrWhiteSpace(config.DisplayName) ? config.Id : config.DisplayName);
                DefaultShareProviderCombo.Items.Add(item);
                if (string.Equals(config.Id, _current.DefaultShareProviderId, StringComparison.Ordinal))
                {
                    selected = item;
                }
            }

            DefaultShareProviderCombo.SelectedItem = selected ?? DefaultShareProviderCombo.Items[0];
        }
        finally
        {
            _loadingShareProviders = false;
        }
    }

    private void DefaultShareProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingShareProviders || DefaultShareProviderCombo.SelectedItem is not ShareProviderComboItem item || item.Id.Length == 0)
        {
            return;
        }
        _current = _current with { DefaultShareProviderId = item.Id };
    }

    private void ManageProvidersButton_Click(object sender, RoutedEventArgs e)
    {
        var window = new ShareProvidersWindow(_current)
        {
            Owner = this,
        };
        window.ShowDialog();

        // ShareProvidersWindow persists its own edits immediately (see this window's own field-level
        // doc comment on _current) - reload from disk so this window's combo/eventual Save reflect
        // whatever the user just changed, rather than the snapshot taken when Settings was opened.
        _current = SettingsStore.Load() with
        {
            // Every OTHER field in this window is still only staged locally until Save is clicked -
            // only ShareProviders is meant to have been persisted by the sub-window (which never
            // touches DefaultShareProviderId - see ShareProvidersWindow.RemoveAndSave for the one
            // exception, clearing it when its own current provider is removed, a narrow case
            // ShareManager.ResolveDefault already tolerates by falling back to the first enabled
            // provider), so pull just that one field off the freshly-loaded settings and keep
            // everything else - INCLUDING DefaultShareProviderId - as this window's own in-progress
            // (possibly unsaved) edits. DefaultShareProviderId is edited by THIS window's own combo
            // (DefaultShareProviderCombo_SelectionChanged, staged onto _current same as every other
            // field below); pulling it from disk here would silently discard a combo selection the
            // user made just before clicking Providers... to double-check something, snapping it back
            // to the stale on-disk value the instant this dialog closes.
            HotkeyModifiers = _current.HotkeyModifiers,
            HotkeyVirtualKey = _current.HotkeyVirtualKey,
            SaveDirectory = _current.SaveDirectory,
            AutoSaveHdrCopy = _current.AutoSaveHdrCopy,
            CopyOnSelect = _current.CopyOnSelect,
            ColorPickerEnabled = _current.ColorPickerEnabled,
            ToneMapKneeOverride = _current.ToneMapKneeOverride,
            ToneMapPeakOverride = _current.ToneMapPeakOverride,
            RunAtStartup = _current.RunAtStartup,
            DefaultShareProviderId = _current.DefaultShareProviderId,
        };
        RefreshShareProvidersUi();
    }

    /// <summary>Bug 6 UX: while the elevated task is installed, "Start with Windows" is CHECKED and
    /// DISABLED (you cannot have admin-startup without login-startup - the task's onlogon trigger
    /// implies it), with a hint explaining why instead of a mysteriously locked box.</summary>
    private void ApplyRunAtStartupLockState(bool elevatedTaskInstalled)
    {
        RunAtStartupCheckBox.IsEnabled = !elevatedTaskInstalled;
        if (elevatedTaskInstalled)
        {
            RunAtStartupCheckBox.IsChecked = true;
        }

        RunAtStartupHintText.Text = elevatedTaskInstalled
            ? "Implied by \"Run as administrator\" below - its scheduled task starts RoeSnip at login."
            : string.Empty;
        RunAtStartupHintText.Visibility = elevatedTaskInstalled ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshElevationStatusText()
    {
        bool elevatedNow;
        try
        {
            elevatedNow = ElevationManager.IsProcessElevated();
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: could not read process elevation state: {ex.Message}");
            elevatedNow = false;
        }

        ElevationStatusText.Text = $"Currently: {(elevatedNow ? "running as administrator" : "not elevated")}";
    }

    private void ChangeHotkeyButton_Click(object sender, RoutedEventArgs e)
    {
        CancelShortcutCapture();
        _capturing = KeyCaptureTarget.Hotkey;

        // Bug 2: if the CURRENTLY registered hotkey (e.g. bare PrintScreen) stays registered
        // while capturing, RegisterHotKey has already claimed that keystroke system-wide and
        // Windows delivers it as WM_HOTKEY straight to the global hotkey window - never as a key
        // event to this (focused) window - so capture could never see it land, most visibly for
        // re-binding PrintScreen back onto itself. Suspend it for the duration of capture; it is
        // restored the moment a key is committed (CommitCapturedKey) or this window closes
        // (Closed handler) without one ever being committed.
        _suspendGlobalHotkey();

        HotkeyDisplay.Text = "Press a key combination...";
        Focus();
        Keyboard.Focus(this);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (_capturing == KeyCaptureTarget.None)
        {
            base.OnPreviewKeyDown(e);
            return;
        }

        e.Handled = true;

        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        {
            return; // still waiting for a non-modifier key
        }

        if (_capturing == KeyCaptureTarget.Hotkey)
        {
            CommitCapturedKey(key);
        }
        else
        {
            CommitCapturedShortcut(key);
        }
    }

    /// <summary>Bug 2: PrintScreen (VK_SNAPSHOT) is a long-standing Windows quirk - it generates
    /// only a WM_KEYUP, never a WM_KEYDOWN, to whichever window has focus - so it can only ever be
    /// captured here, not in OnPreviewKeyDown above. Every other key is already handled on key-down
    /// and just passes through normally here.</summary>
    protected override void OnPreviewKeyUp(KeyEventArgs e)
    {
        if (_capturing != KeyCaptureTarget.Hotkey)
        {
            base.OnPreviewKeyUp(e);
            return;
        }

        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key != Key.PrintScreen)
        {
            base.OnPreviewKeyUp(e);
            return;
        }

        e.Handled = true;
        CommitCapturedKey(key);
    }

    private void CommitCapturedKey(Key key)
    {
        if (key == Key.Escape)
        {
            // Escape cancels, as for the overlay shortcuts: the binding stays what it was.
            _capturing = KeyCaptureTarget.None;
            HotkeyDisplay.Text = DescribeHotkey(_pendingModifiers, _pendingVirtualKey);
            _resumeGlobalHotkey();
            return;
        }

        uint modifiers = 0;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) modifiers |= NativeMethods.MOD_CONTROL;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) modifiers |= NativeMethods.MOD_ALT;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) modifiers |= NativeMethods.MOD_SHIFT;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Windows)) modifiers |= NativeMethods.MOD_WIN;

        _pendingModifiers = modifiers;
        _pendingVirtualKey = (uint)KeyInterop.VirtualKeyFromKey(key);
        _capturing = KeyCaptureTarget.None;
        HotkeyDisplay.Text = DescribeHotkey(_pendingModifiers, _pendingVirtualKey);

        // Bug 5: capture is over - resume the global hotkey (still the OLD/saved binding; the new
        // one only takes effect on Save) so PrintScreen keeps triggering snips while this window
        // stays open deciding whether to Save or Cancel the new binding.
        _resumeGlobalHotkey();
    }

    private void ChangeCopyShortcutButton_Click(object sender, RoutedEventArgs e) =>
        BeginShortcutCapture(KeyCaptureTarget.CopyShortcut);

    private void ChangeUploadShortcutButton_Click(object sender, RoutedEventArgs e) =>
        BeginShortcutCapture(KeyCaptureTarget.UploadShortcut);

    /// <summary>Unlike the hotkey, the global hotkey stays armed here: a shortcut only means
    /// something inside the overlay, so nothing system-wide competes for the keystroke.</summary>
    private void BeginShortcutCapture(KeyCaptureTarget target)
    {
        if (_capturing == KeyCaptureTarget.Hotkey)
        {
            return; // finish the hotkey first; its capture holds the global hotkey suspended
        }
        CancelShortcutCapture();
        _capturing = target;
        ShortcutDisplayFor(target).Text = "Press a key combination...";
        Focus();
        Keyboard.Focus(this);
    }

    private void CancelShortcutCapture()
    {
        if (_capturing is KeyCaptureTarget.CopyShortcut or KeyCaptureTarget.UploadShortcut)
        {
            _capturing = KeyCaptureTarget.None;
            RefreshShortcutDisplays();
        }
    }

    private void CommitCapturedShortcut(Key key)
    {
        if (key == Key.Escape)
        {
            CancelShortcutCapture();
            return;
        }

        uint modifiers = 0;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) modifiers |= NativeMethods.MOD_CONTROL;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) modifiers |= NativeMethods.MOD_ALT;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) modifiers |= NativeMethods.MOD_SHIFT;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Windows)) modifiers |= NativeMethods.MOD_WIN;
        uint virtualKey = (uint)KeyInterop.VirtualKeyFromKey(key);

        bool copy = _capturing == KeyCaptureTarget.CopyShortcut;
        string? rejection = RoeSnip.Core.Settings.OverlayShortcuts.Rejection(
            modifiers, virtualKey,
            copy ? "Upload" : "Copy",
            copy ? _pendingUploadModifiers : _pendingCopyModifiers,
            copy ? _pendingUploadVirtualKey : _pendingCopyVirtualKey,
            _pendingModifiers, _pendingVirtualKey);
        if (rejection is not null)
        {
            ShortcutDisplayFor(_capturing).Text = $"{rejection} - press another combination...";
            return;
        }

        if (copy)
        {
            _pendingCopyModifiers = modifiers;
            _pendingCopyVirtualKey = virtualKey;
        }
        else
        {
            _pendingUploadModifiers = modifiers;
            _pendingUploadVirtualKey = virtualKey;
        }
        _capturing = KeyCaptureTarget.None;
        RefreshShortcutDisplays();
    }

    private System.Windows.Controls.TextBox ShortcutDisplayFor(KeyCaptureTarget target) =>
        target == KeyCaptureTarget.CopyShortcut ? CopyShortcutDisplay : UploadShortcutDisplay;

    private void RefreshShortcutDisplays()
    {
        CopyShortcutDisplay.Text = DescribeHotkey(_pendingCopyModifiers, _pendingCopyVirtualKey);
        UploadShortcutDisplay.Text = DescribeHotkey(_pendingUploadModifiers, _pendingUploadVirtualKey);
    }

    private void RunElevatedCheckBox_Checked(object sender, RoutedEventArgs e) => ToggleElevatedStartup(enable: true);

    private void RunElevatedCheckBox_Unchecked(object sender, RoutedEventArgs e) => ToggleElevatedStartup(enable: false);

    /// <summary>Drives the "Run as administrator" checkbox. If this process is already elevated, the
    /// task is created/deleted in-process - no UAC needed. Otherwise a second RoeSnip.exe is
    /// launched with Verb=runas and the matching hidden --enable/--disable-elevated-startup verb
    /// (ONE UAC prompt), and this window waits for it to finish before re-querying the real state and
    /// reflecting it back onto the checkbox - so the checkbox always ends up showing what actually
    /// happened, not what the user clicked (it reverts on a cancelled UAC prompt, a failed schtasks
    /// call, etc).</summary>
    private void ToggleElevatedStartup(bool enable)
    {
        if (_loadingElevationState)
        {
            return;
        }

        bool wasInstalled;
        try
        {
            wasInstalled = ElevationManager.IsElevatedTaskInstalled();
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: could not read elevated-startup task state: {ex.Message}");
            wasInstalled = !enable; // assume the toggle is meaningful; proceed
        }

        if (enable == wasInstalled)
        {
            return; // already in the desired state (e.g. the reconciliation below re-set IsChecked)
        }

        if (ElevationManager.IsProcessElevated())
        {
            ApplyElevatedStartupChange(enable);
        }
        else
        {
            RunElevatedViaUac(enable);
        }

        bool nowInstalled;
        try
        {
            nowInstalled = ElevationManager.IsElevatedTaskInstalled();
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: could not re-read elevated-startup task state: {ex.Message}");
            nowInstalled = wasInstalled;
        }

        if (nowInstalled != (RunElevatedCheckBox.IsChecked == true))
        {
            _loadingElevationState = true;
            RunElevatedCheckBox.IsChecked = nowInstalled;
            _loadingElevationState = false;
        }

        ApplyRunAtStartupLockState(nowInstalled);
        RefreshElevationStatusText();

        if (enable && nowInstalled && !wasInstalled)
        {
            if (OwnedMessageWindow.ShowYesNo(
                this, "Elevated startup is enabled. Restart RoeSnip as administrator now?"))
            {
                RestartElevatedNow();
            }
        }
    }

    /// <summary>In-process path (this window's process is already elevated): create/delete the task
    /// directly, then apply the same HKCU-Run-key interplay the CLI verbs apply (see
    /// StartupManager's doc comment) using the live checkbox state, since settings.json may not yet
    /// reflect an unsaved change to RunAtStartupCheckBox in this dialog session.</summary>
    private void ApplyElevatedStartupChange(bool enable)
    {
        try
        {
            if (enable)
            {
                string exePath = Environment.ProcessPath
                    ?? System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName
                    ?? throw new InvalidOperationException("Could not determine the current executable path.");
                ElevationManager.EnableElevatedStartup(exePath);
                StartupManager.SetRunAtStartup(false);
            }
            else
            {
                ElevationManager.DisableElevatedStartup();
                StartupManager.SetRunAtStartup(RunAtStartupCheckBox.IsChecked == true);
            }
        }
        catch (Exception ex)
        {
            OwnedMessageWindow.ShowOk(this, $"Failed to update elevated startup: {ex.Message}");
        }
    }

    /// <summary>Non-elevated path: relaunch RoeSnip.exe elevated (one UAC prompt) with the matching
    /// hidden verb, wait for it, and surface any failure. A cancelled UAC prompt raises
    /// Win32Exception 1223 - that's treated as a silent no-op (the checkbox reverts via the
    /// re-query in the caller), not an error dialog, since the user made an explicit choice.</summary>
    private void RunElevatedViaUac(bool enable)
    {
        try
        {
            string exePath = Environment.ProcessPath
                ?? System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName
                ?? throw new InvalidOperationException("Could not determine the current executable path.");

            // Bugs 1 & 7: drain any stale error left by a PREVIOUS attempt before launching, so a
            // failure this time can't be misattributed to (or masked by) leftover content from an
            // earlier session.
            _ = ElevationManager.ConsumeLastError();

            var psi = new System.Diagnostics.ProcessStartInfo(exePath)
            {
                UseShellExecute = true,
                Verb = "runas",
            };
            psi.ArgumentList.Add(enable ? "--enable-elevated-startup" : "--disable-elevated-startup");

            using var process = System.Diagnostics.Process.Start(psi);
            process?.WaitForExit();

            if (process is null || process.ExitCode != 0)
            {
                // Bugs 1 & 7: UseShellExecute=true (required for the runas verb) cannot redirect the
                // elevated child's stdout/stderr, and this is a console-less WinExe, so the real
                // schtasks failure used to be completely invisible - the checkbox just silently
                // reverted. The elevated verb (ElevationManager.RunEnableElevatedStartupCli /
                // RunDisableElevatedStartupCli) relays its failure reason through a temp file for
                // exactly this case.
                string? detail = ElevationManager.ConsumeLastError();
                string baseMessage = enable
                    ? "Failed to enable elevated startup."
                    : "Failed to disable elevated startup.";
                string fullMessage = detail is null ? baseMessage : $"{baseMessage}\n\n{detail}";
                OwnedMessageWindow.ShowOk(this, fullMessage);
            }
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // User clicked "No" on the UAC prompt - nothing changed; the checkbox reverts silently.
        }
        catch (Exception ex)
        {
            OwnedMessageWindow.ShowOk(this, $"Failed to update elevated startup: {ex.Message}");
        }
    }

    /// <summary>Restarts RoeSnip elevated after enabling the task: spawns a detached helper that
    /// waits a beat then runs the task, so the mutex/pipe used for single-instance enforcement is
    /// free by the time the elevated instance starts (this window's process is exiting right after,
    /// not waiting around to hand off the mutex itself).</summary>
    private void RestartElevatedNow()
    {
        // Bug 1/7 hardening: only ever attempt the relaunch if the task genuinely exists. The one
        // call site already gates on this (ToggleElevatedStartup only offers the restart prompt when
        // nowInstalled is true), but this must not claim a relaunch will happen if enabling actually
        // failed, so check again directly rather than trusting the caller alone.
        if (!ElevationManager.IsElevatedTaskInstalled())
        {
            OwnedMessageWindow.ShowOk(this, "Cannot restart elevated: the scheduled task is not installed.");
            return;
        }

        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                // Bug 1 had TWO layers, both verified and both fixed here:
                // (1) Use a RAW Arguments string, NOT ArgumentList. A single ArgumentList entry
                //     holding this compound command (it contains & and >) gets wrapped in quotes,
                //     and cmd.exe's /c quote handling then mis-parses it so the chained command after
                //     "&" never runs at all. A raw string lets cmd see the operators directly.
                // (2) Use ping for the ~1s settle delay (lets this exiting instance release its
                //     single-instance mutex/pipe before the elevated one starts), NOT timeout:
                //     timeout reads the console and aborts with "Input redirection is not supported"
                //     under CreateNoWindow (no console), which short-circuited "&&". "&" runs
                //     schtasks regardless of ping's exit code.
                Arguments = $"/c ping -n 2 127.0.0.1 >nul & schtasks /run /tn \"{ElevationManager.TaskName}\"",
            };
            System.Diagnostics.Process.Start(psi);
        }
        catch (Exception ex)
        {
            OwnedMessageWindow.ShowOk(this, $"Failed to restart RoeSnip elevated: {ex.Message}");
            return;
        }

        // Exits the WinForms message loop TrayApp.RunInstance() is running (this app's UI thread is
        // WinForms, not WPF - there is no App.xaml/System.Windows.Application instance to shut down).
        // The new elevated instance takes the single-instance mutex once this process has fully exited.
        System.Windows.Forms.Application.Exit();
    }

    private void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            SelectedPath = SaveDirectoryBox.Text,
        };

        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            SaveDirectoryBox.Text = dialog.SelectedPath;
        }
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (!TryValidateToneMapOverrides(out double? kneeOverride, out double? peakOverride, out string? validationError))
        {
            OwnedMessageWindow.ShowOk(this, validationError ?? "Invalid tone-map override.");
            return;
        }

        bool runAtStartup = RunAtStartupCheckBox.IsChecked == true;

        // Based on _current, not _original: _current already reflects any ShareProviders/
        // DefaultShareProviderId edits made (and self-persisted) via ManageProvidersButton_Click - see
        // that field's own doc comment. Every other field below is still this window's own normal
        // deferred-until-Save behavior, unchanged.
        var updated = _current with
        {
            HotkeyModifiers = _pendingModifiers,
            HotkeyVirtualKey = _pendingVirtualKey,
            CopyShortcutModifiers = _pendingCopyModifiers,
            CopyShortcutVirtualKey = _pendingCopyVirtualKey,
            UploadShortcutModifiers = _pendingUploadModifiers,
            UploadShortcutVirtualKey = _pendingUploadVirtualKey,
            SaveDirectory = SaveDirectoryBox.Text,
            AutoSaveHdrCopy = AutoSaveHdrCheckBox.IsChecked == true,
            CopyOnSelect = CopyOnSelectCheckBox.IsChecked == true,
            ColorPickerEnabled = ColorPickerCheckBox.IsChecked == true,
            TakeOverSystemPrintScreen = TakeOverPrintScreenCheckBox.IsChecked != false,
            ToneMapKneeOverride = kneeOverride,
            ToneMapPeakOverride = peakOverride,
            RunAtStartup = runAtStartup,
            UpdateCheckFrequency = (UpdateFrequencyCombo.SelectedItem as UpdateFrequencyComboItem)?.Tag
                ?? _current.UpdateCheckFrequency,
        };
        updated = ApplyRecordingFields(updated);

        // Bug 4: make sure Browse/first-save never hit a missing folder. Non-fatal - save-time
        // paths (OverlayController, RecordingController, Program's BuildOutputPath) already create
        // it too, so a failure here just means that fallback does the work instead.
        try
        {
            System.IO.Directory.CreateDirectory(updated.SaveDirectory);
        }
        catch (Exception ex)
        {
            OwnedMessageWindow.ShowOk(this, $"Could not create the save directory: {ex.Message}");
        }

        try
        {
            // When the elevated task is installed, its own onlogon trigger owns startup (see
            // StartupManager's doc comment) - keep the Run key clear rather than writing the
            // checkbox's raw value, regardless of what RunAtStartupCheckBox shows.
            bool elevatedTaskInstalled = ElevationManager.IsElevatedTaskInstalled();
            StartupManager.SetRunAtStartup(elevatedTaskInstalled ? false : runAtStartup);
        }
        catch (Exception ex)
        {
            OwnedMessageWindow.ShowOk(this, $"Failed to update the Windows startup entry: {ex.Message}");
        }

        try
        {
            SettingsStore.Save(updated);
        }
        catch (Exception ex)
        {
            OwnedMessageWindow.ShowOk(this, $"Failed to save settings: {ex.Message}");
            return;
        }

        _onSaved(updated);
        Close();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => Close();

    private static double? ParseNullableDouble(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            ? value
            : null;
    }

    /// <summary>Validates the raw Knee/Peak override text boxes before they're allowed into
    /// RoeSnipSettings (audit finding F). ToneMapper.MapToSdr also defensively sanitizes bad values
    /// at map-time (never trust options end-to-end), but bad input must never be SAVED in the first
    /// place: a Knee/Peak pair with PeakOverride == Knee divides by zero downstream (NaN -> HDR
    /// highlights render as black, since Math.Clamp does not clamp NaN), and Knee greater than Peak
    /// silently hard-clips the entire frame - exactly the failure mode this app exists to prevent.
    /// Blank boxes mean "no override" (null), matching the pre-existing ParseNullableDouble
    /// behavior. Returns false (with a user-facing message, matching this window's existing
    /// MessageBox-on-failure pattern) if either box contains non-blank text that fails to parse, or
    /// a Knee/Peak pair that would misbehave.</summary>
    private bool TryValidateToneMapOverrides(out double? kneeOverride, out double? peakOverride, out string? error)
    {
        kneeOverride = null;
        peakOverride = null;
        error = null;

        string kneeText = KneeOverrideBox.Text;
        if (!string.IsNullOrWhiteSpace(kneeText))
        {
            if (!double.TryParse(kneeText, NumberStyles.Float, CultureInfo.InvariantCulture, out double knee)
                || !double.IsFinite(knee) || knee < 0.5 || knee > 0.99)
            {
                error = "Knee override must be a number between 0.5 and 0.99 (or blank for automatic).";
                return false;
            }
            kneeOverride = knee;
        }

        string peakText = PeakOverrideBox.Text;
        if (!string.IsNullOrWhiteSpace(peakText))
        {
            if (!double.TryParse(peakText, NumberStyles.Float, CultureInfo.InvariantCulture, out double peak)
                || !double.IsFinite(peak))
            {
                error = "Peak override must be a number (or blank for automatic).";
                return false;
            }

            double effectiveKnee = kneeOverride ?? 0.90;
            double minPeak = effectiveKnee + 0.05;
            if (peak < minPeak)
            {
                error = $"Peak override must be at least {minPeak.ToString("0.00", CultureInfo.InvariantCulture)} " +
                        $"(0.05 above the knee, {effectiveKnee.ToString("0.00", CultureInfo.InvariantCulture)}).";
                return false;
            }
            peakOverride = peak;
        }

        return true;
    }

    internal static string DescribeHotkey(uint modifiers, uint virtualKey)
    {
        var parts = new List<string>();
        if ((modifiers & NativeMethods.MOD_CONTROL) != 0) parts.Add("Ctrl");
        if ((modifiers & NativeMethods.MOD_ALT) != 0) parts.Add("Alt");
        if ((modifiers & NativeMethods.MOD_SHIFT) != 0) parts.Add("Shift");
        if ((modifiers & NativeMethods.MOD_WIN) != 0) parts.Add("Win");
        parts.Add(DescribeVirtualKey(virtualKey));
        return string.Join("+", parts);
    }

    /// <summary>Bug 3: the old code printed raw hex ("VK 0x53") for every key except PrintScreen.
    /// Prefers the Win32 GetKeyNameText (via the scan code from MapVirtualKey), which returns the
    /// real, localized key name exactly as the OS itself would label it ("S", "F5", ...); falls
    /// back to WPF's KeyInterop if that ever fails, and finally to the old raw-hex text so a
    /// completely unrecognized virtual-key code still displays something.</summary>
    private static string DescribeVirtualKey(uint virtualKey)
    {
        if (virtualKey == NativeMethods.VK_SNAPSHOT)
        {
            return "PrintScreen";
        }

        try
        {
            uint scanCode = NativeMethods.MapVirtualKey(virtualKey, NativeMethods.MAPVK_VK_TO_VSC);
            if (scanCode != 0)
            {
                int lParam = (int)(scanCode << 16);
                var buffer = new System.Text.StringBuilder(64);
                int length = NativeMethods.GetKeyNameText(lParam, buffer, buffer.Capacity);
                if (length > 0)
                {
                    return buffer.ToString();
                }
            }
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: GetKeyNameText failed for vk 0x{virtualKey:X2}: {ex.Message}");
        }

        try
        {
            Key key = KeyInterop.KeyFromVirtualKey((int)virtualKey);
            if (key != Key.None)
            {
                return key.ToString();
            }
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: KeyFromVirtualKey failed for vk 0x{virtualKey:X2}: {ex.Message}");
        }

        return $"VK 0x{virtualKey:X2}";
    }
}
