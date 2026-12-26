# Cross-platform parity tracker (WPF RoeSnip vs Avalonia RoeSnip.App)

Synthesized 2026-07-13 from an eight-way subsystem audit comparing src/RoeSnip (the mature
WPF app, source of truth for behavior) against src/RoeSnip.App + RoeSnip.Core +
RoeSnip.Platform.{Windows,Linux,MacOS} (the port). "1:1" means the Avalonia app on Windows
behaves identically to the WPF app; on Linux/macOS as close as the OS allows, degrading
gracefully behind Platform.* rather than taking a hard Windows dependency in shared code.

Items are ordered by dependency and value: shared-Core extractions and load-bearing
infrastructure first, then features, then polish. Every item must leave the whole solution
green (dotnet build RoeSnip.sln -c Release; dotnet test RoeSnip.sln -c Release --no-build)
and be independently committable. The WPF app must not be destabilized by any item; where an
item retargets WPF code onto a Core extraction, behavior must be byte-identical and the
existing WPF test suite is the proof.

## Work items (ordered)

- [x] 01-core-settings: Extend Core RoeSnipSettings toward the WPF field set (color picker,
      magnifier, text annotation, palette fields) and add JsonStringEnumConverter to
      SettingsStore before any enum-bearing field lands. (S)
      Landed ColorPickerEnabled, RecentPickedColors, the 6 legacy ColorFormatShow* bools,
      MagnifierSampleRadius, the 4 TextFont*/Text* fields, and CustomColors/PaletteColors  - 
      every no-new-type field this item covers. ColorFormats/ShareProviders/GifSizePreset/
      Mp4SizePreset intentionally NOT ported here (need new types / land with items 11 & 20).
      JsonStringEnumConverter added to SettingsStore ahead of any Core enum field so it's in
      place before one lands. No platform-specific behavior; identical on all three OSes.
- [x] 02-capture-exclusion: Platform capture-exclusion seam (WDA_EXCLUDEFROMCAPTURE on
      Windows, documented no-op elsewhere) applied to the Avalonia OverlayWindow, honoring
      ROESNIP_DIAG_NOEXCLUDE. (M)
      Landed src/RoeSnip.App/AppShell/WindowCaptureExclusion.cs (Apply/ClearOnOwnWindows/
      Restore, OperatingSystem.IsWindows() runtime-guarded so the net8.0 TFM still compiles),
      called from OverlayWindow's Opened handler once the platform handle exists. Live-verified
      on Windows: started a standalone RoeSnip.App instance, triggered its overlay ("capture"
      verb), confirmed every overlay HWND reports GetWindowDisplayAffinity = 0x11
      (WDA_EXCLUDEFROMCAPTURE), then ran a second-process headless --capture and confirmed the
      resulting PNG shows the clean desktop behind the overlay, not the overlay's own dim/
      chrome. Linux/macOS: documented no-op (already recorded under Accepted limitations below)
      - X11/Wayland expose no per-window capture-exclusion API and Avalonia does not surface
      NSWindow.sharingType.
- [x] 03-automation-pipe: Port the --auto JSON automation pipe (protocol, server, client)
      for the overlay-only command subset; distinct pipe name so both residents coexist. (L)
      Landed src/RoeSnip.App/AppShell/AutomationServer.cs (AutomationProtocol/AutomationServer/
      AutomationClient), pipe name "RoeSnip.App-Automation" (distinct from the WPF app's
      "RoeSnip-Automation"). Implements state/trigger/select/escape/screenshot/confirm(copy|save)
      live against new *ForAutomation hooks on OverlayController/OverlayWindow (a static
      s_activeSession mirroring the WPF app's own, cleared on every exit path including the two
      early-return branches that don't call Finish()). record/preset/fps/chrome are still parsed/
      validated (byte-identical wire shape to WPF, for a future recording port) but return a
      structured "unsupported until recording is ported" error, never "unknown command".
      screenshot is routed through this app's own CaptureService/SdrImage/PngWriter pipeline
      (portable) rather than a Windows-only GDI CopyFromScreen - one simplification: an explicit
      rect must fall within a single monitor (WPF's raw desktop grab could span monitors freely).
      --auto intercepted in Program.Main before any single-instance machinery; --automation
      added to AppComposition.RunTray's hidden-flag allowlist. Ported AutomationProtocolTests +
      AutomationClientTests (keeping the abrupt-close disposal-order regression coverage) into a
      new tests/RoeSnip.App.Tests project (net8.0-windows10.0.22621.0, added to the sln) - 54
      tests, all green. NamedPipeServerStream/NamedPipeClientStream are Unix-domain-socket-backed
      on macOS/Linux, so the whole channel is already portable; nothing Windows-only was added.
      Live-verified on Windows: started a standalone --automation instance (never the user's real
      resident, killed after), drove state/trigger/select/record(unsupported)/confirm
      copy/screenshot(bare + rect + includeExcluded)/confirm save/escape end-to-end over the real
      pipe.
- [x] 04-recording-core-extraction: Move the from-scratch GIF pipeline plus
      MultiMonitorRecording and RecordingSizeEstimator (and their tests) into RoeSnip.Core;
      retarget WPF onto the Core copies with byte-identical output. (L)
      Landed RoeSnip.Core/Recording/{GifEncoder.cs,Gif/*} (GifDelta, GifEncoderOptions,
      GifEncoderStageTimings, GifLzwEncoder, GifNearestColorLut, GifOctreeQuantizer,
      GifSizePreset), RoeSnip.Core/Recording/{MultiMonitorRecording.cs,RecordingSizeEstimator.cs,
      Mp4BitrateEstimator.cs} - the last one a new pure-math extraction of Mp4Encoder.ComputeBitrate
      /AudioAacBytesPerSecond, needed so RecordingSizeEstimator's MP4 term has no Vortice/Media
      Foundation dependency. RoeSnip.csproj now references RoeSnip.Core; the WPF app's own
      GifEncoder.cs became a thin wrapper (its own richer SdrImage, with a WPF-only
      ToBitmapSource() and a recording-cadence reuseOutput overload, gets re-wrapped into a Core
      SdrImage per call with a last-buffer cache so no per-candidate-frame allocation is
      reintroduced) and Mp4Encoder.ComputeBitrate/AudioAacBytesPerSecond now delegate to
      Mp4BitrateEstimator - every existing WPF call site and test (Mp4EncoderTests,
      GifEncoderTests, GifSizeBenchmarkTests, GifEncoderStageProfilingTests,
      GifLzwEncoderRealDecoderTests) kept its own source unmodified beyond `using` fixes.
      TWO DELIBERATE DEVIATIONS from a literal move, both because the WPF app's own types are
      genuinely richer than the portable ones this ticket assumed were shared: (1)
      MultiMonitorRecording is NOT deleted from WPF - its MonitorInfo carries a live HMONITOR
      that WgcCapturer/DesktopDuplicationCapturer read directly, which the portable MonitorInfo
      (opaque BackendKey string, for cross-OS use) has no equivalent for; unifying them means
      refactoring the WPF capture layer, out of scope here. Both copies are independently
      unit-tested. (2) GifLzwEncoderRealDecoderTests stays in RoeSnip.Tests, namespace-retargeted
      only - it verifies GifLzwEncoder's output through WPF's GifBitmapDecoder AND GDI+
      (System.Drawing), both PresentationCore/Windows-only, so it cannot run on Core.Tests'
      portable net8.0 TFM without violating "never drag PresentationCore into Core"; it still
      tests the real (now Core) GifLzwEncoder class, just from the WPF-side project. 4 of the 5
      named Gif tests (GifEncoderByteIdentityRegressionTests, GifDeltaBehaviorTests,
      GifQuantizerAndLzwTests, GifSizePresetTests) plus MultiMonitorRecordingTests (MonitorInfo
      construction adapted to BackendKey/Scale) and RecordingSizeEstimatorTests moved into
      RoeSnip.Core.Tests. 714 -> 770 tests total (482 RoeSnip.Tests + 229 Core.Tests + 54
      App.Tests + 5 Platform.Windows.Tests), all green.
- [x] 05-annotation-history: Port AnnotationHistory (Add/Remove/Replace command model with a
      real redo branch) and wire Undo/Redo shortcuts in the Avalonia overlay. (M) AnnotationHistory
      moved into RoeSnip.Core.Overlay verbatim (WPF's own copy is left untouched - only the
      Avalonia AnnotationLayer now shares it, to avoid touching the frozen WPF app). Avalonia
      AnnotationLayer's placement/text-commit paths now route through history.Add instead of a
      bare list.Add, and Undo()/Redo()/Clear() mirror WPF's (minus the Select-tool Deselect()
      calls, since Feature B doesn't exist in the port yet - that's item 07). Ctrl+Z/Ctrl+Y/
      Ctrl+Shift+Z wired in OverlayWindow.axaml.cs's key handler, same bindings as WPF. Redo
      toolbar button is item 08. 19 AnnotationHistoryTests ported verbatim into
      RoeSnip.Core.Tests (against a plain string payload, proving the class stays
      framework-free). No linux/mac degradation - this is pure model logic.
- [x] 06-highlight-pixelate-magnifier: Highlight and Pixelate annotation tools (incl.
      PreviewSource wiring and the pixelate loupe UX) plus magnifier parity (wheel-adjustable
      SampleRadius, fixed footprint, click-to-copy). (L)
      Avalonia AnnotationTool gained Highlight (Freehand polyline, ~35% alpha, 3x width, flat
      caps - Avalonia's Pen has one LineCap for both ends, unlike WPF's separate Start/End, so
      both just get Flat) and Pixelate. AnnotationLayer.PreviewSource now holds the raw frozen
      SdrImage (set once by OverlayWindow right after it builds its own preview bitmap); Pixelate
      rendering is a new RoeSnip.Core.Overlay.PixelateMosaic (box-average shrink + implicit
      nearest-neighbor upscale as flat-colored block rectangles, computed directly rather than
      through WPF's CroppedBitmap+TransformedBitmap+BitmapScalingMode.NearestNeighbor pipeline,
      which Avalonia has no equivalent for) - pure, unit-tested (5 new RoeSnip.Core.Tests),
      identical on screen and at export since both draw through the same AnnotationLayer.Draw.
      ToolbarControl gained Highlight/Pixelate buttons in WPF's exact order (after Freehand,
      before Text), same Focusable=false/always-visible pattern as every other tool button.
      Magnifier: SampleRadius is now wheel-adjustable (1..15, clamped, seeded from
      RoeSnipSettings.MagnifierSampleRadius at OverlayWindow construction) with a genuinely
      FIXED loupe footprint (154 DIP, matching WPF's historical fixed size) - the per-swatch
      size scales instead of the widget; ShowColorReadout suppresses the hex/RGB/nits lines
      (kept as the existing 3 lines; format-catalog-driven lines are item 22) down to just the
      pixel grid, wired to `ColorPickerEnabled && tool != Pixelate` at OverlayWindow's own
      pointer-move handler (WPF OverlayWindow.xaml.cs:1056) - click-to-copy is a Magnifier
      OnPointerPressed override, matching WPF's own OnMouseLeftButtonDown mechanism exactly
      (including its reachability: the window's own tunnel-routed pointer handler pre-handles
      most clicks before they'd reach this, same as WPF's Preview/Bubble split - it's here for
      the cases that fall through, and for the future standalone eyedropper, item 22). Added
      OverlayWindow's first PointerWheelChanged handler (tunnel-routed), deliberately scoped to
      ONLY the loupe-zoom half of WPF's 140-line wheel handler (OverlayWindow.xaml.cs:2253-2394):
      Pixelate tool or no tool active zooms SampleRadius and persists it via a new mutable
      _liveSettings field (renamed from the old readonly _settings) + TrySaveLiveSettings,
      mirroring WPF's own pattern. In-progress/selected-shape stroke and font resizing is
      explicitly NOT ported here - there is no selected-shape or in-progress-stroke-resize
      concept in the port yet (Feature B, item 07) - the wheel handler's doc comment says so
      and item 07 is expected to extend this same handler rather than add a second one.
      [x] WPF's magnifier show/hide gating (IsMagnifierActive, MouseLeave/Deactivated hide) is
      now ported: the loupe shows only while placing a selection or blur region and hides on the
      monitors the pointer left. No
      linux/mac degradation - this is pure rendering/model logic, no OS-specific behavior.
      Build + full test suite green (791 tests: 482 WPF + 250 Core + 54 App + 5 Platform.Windows).
      Live-verified on Windows: started a standalone --automation instance (never the user's
      resident, killed after), triggered the overlay, selected a region, and screenshotted the
      desktop (includeExcluded) to confirm the toolbar renders Select/Rect/Ellipse/Arrow/Line/
      Freehand/Highlight/Pixelate/Text in that exact order with the correct icons.
- [x] 07-select-edit: The whole Feature B select/edit subsystem: selection with same-tool
      gate, hit-testing, move/resize/endpoint drag, delete, text re-edit, wheel resize,
      selection chrome with the luminance-based handle fill contrast rule. (XL)
      Ported WPF's AnnotationLayer.cs:308-921 wholesale into the Avalonia AnnotationLayer:
      IsEditable/IsRectResizable/IsClickEditableTool, EditableBounds, HitsShapeBody (with the
      Shift/Ctrl interiorGrab relaxation), HitTestEditable (restrictToTool same-tool gate),
      HitTestSelectedHandle (8 rect handles) and HitTestSelectedEndpoint (Line/Arrow), Select/
      Deselect, BeginDragSelected/EndDragSelected/CommitPendingDrag (snapshot-diff-into-one-
      Replace gesture model - unit-tested proving a 3-notch wheel gesture collapses into ONE
      undo step, not three), TranslateSelected (frame-bounds clamped), SetSelectedRect/
      SetSelectedEndpoint/SetSelectedStrokeWidth/SetSelectedPixelateBlock/SetSelectedFontSize,
      DeleteSelected, ReplaceShape (text re-edit), plus the selection chrome (dashed gold
      outline, flat square handles) and the pixelate gray-dotted placement chrome WPF keeps
      right next to it (806-831) - item 06 hadn't landed that half yet, so it's included here;
      both stay screen-only, excluded from RenderForExport exactly like WPF. The pure geometry/
      color-math slice with zero UI-framework dependency (DistanceToSegment, WCAG
      RelativeLuminance, the near-mid-gray inverse-fill fallback rule) moved into a new
      RoeSnip.Core.Overlay.AnnotationGeometry, unit-tested directly (9 new RoeSnip.Core.Tests);
      the WPF app keeps its own inline copy of this same math untouched. AnnotationShape's
      StrokeWidthPx is now a mutable setter (was init-only) and gained Clone(), mirroring WPF's
      own field exactly - Feature B's snapshot-before/diff-after gesture model needs both.
      OverlayWindow.axaml.cs: DragMode gained SelectedMove/SelectedResize/SelectedEndpoint
      (WPF's Spanning* modes have no port yet, item 09); the pointer-pressed click-priority
      chain, pointer-move drag routing, and pointer-released gesture-end handling all mirror
      WPF's (modifier-grab via PointerEventArgs.KeyModifiers - Avalonia's direct analog of
      WPF's Keyboard.Modifiers). Delete/Back deletes a selection, Esc deselects before
      escalating to CancelStage, double-click on a Text shape reopens the inline editor as a
      Replace (BeginTextReEdit, reusing BeginTextEditor's machinery with an editingExisting
      param). The wheel handler now covers the full WPF range (2253-2345): active-text-editor
      font resize, mid-drag SetInProgressStrokeWidth, and the selected-shape branch funneled
      through BeginDragSelected/CommitPendingDrag, falling through to the existing loupe-zoom
      only when none of those apply. Toolbar's ToolSelected handler now commits any open text
      editor first and drops a tool-mismatched selection on a drawing-tool switch, matching
      WPF's ShowToolbar wiring. Two deliberate degradations from the cursor vocabulary gap
      (both Windows/Linux/macOS-uniform, not OS-specific): Avalonia's StandardCursorType has no
      generic diagonal resize cursor, so the Line/Arrow endpoint cursor's diagonal buckets reuse
      TopLeftCorner/TopRightCorner instead of dedicated SizeNWSE/SizeNESW glyphs; and there is
      no ToolCursorCache-style custom per-tool brush cursor bitmap in this port (a drawing tool
      still shows a plain crosshair, same as before this item), so only the hand/handle/endpoint
      affordance over an already-placed shape was added on top of it. SizeInput's numeric clamp
      ranges (1-32px stroke, 6-96pt font) are duplicated as local consts pending item 08's actual
      SizeInput port. Live-verified on Windows: standalone --automation instance (killed after),
      triggered the overlay, made a selection, screenshotted (includeExcluded) confirming the
      toolbar (Select tool checked) and crop-selection adorner render cleanly with the new
      AnnotationLayer/OverlayWindow code in the render/input path; full click-drag annotation
      interaction (placing/selecting/resizing a shape) has no automation-pipe surface to drive
      it and remains an interactive-session verification gap, an interactive-session
      gap (see docs/testing.md). No linux/mac degradation -
      this is pure pointer/keyboard/rendering logic with no OS-specific behavior; the two cursor-
      vocabulary approximations above apply identically on every OS.
      Build + full test suite green (817 tests: 482 WPF + 260 Core + 70 App + 5 Platform.Windows).
- [x] 08-toolbar-parity: Popup-safe toolbar hit routing first, then the 10-slot persisted
      palette with right-click Replace, numeric size ComboBox (SizeInput), text style row
      (Bold/Italic + font family on the shape model), and the Redo button. (L)
      OverlayWindow.IsWithin (was toolbar-only visual-parent walk) now mirrors WPF's
      IsWithinToolbar exactly: prefers the LOGICAL parent at each step (Avalonia.Visual itself
      implements ILogical, so this needed no new bridging), falls back to visual, and treats a walk
      that dead-ends outside the window as popup chrome (the size/font ComboBox dropdowns, the
      palette's right-click menus, the Replace flyout all render in a disconnected PopupRoot, same
      as WPF's own Popup) - this had to land first since every popup-bearing control below depends
      on it. Also converted to an instance method + reused to hand keyboard focus back to the
      window on any toolbar click that isn't into the size box (mirrors WPF OverlayWindow.xaml.cs
      :706-717). SwatchPalette.cs and SizeInput.cs ported verbatim into RoeSnip.App/Overlay (both
      framework-free, so - like item 05's AnnotationHistory - this is a parallel copy, not a shared
      Core extraction; WPF's own copies stay untouched). Palette: ToolbarControl.SetPaletteColors
      rebuilds the 10-slot row from SwatchPalette.EffectivePalette every toolbar show; each swatch's
      ContextMenu has exactly one "Replace..." item, which shows a new ColorReplaceFlyout (a
      DefaultColors quick-pick grid + a typed "#RRGGBB" TextBox) - the closest in-toolkit
      substitute for WPF's System.Windows.Forms.ColorDialog, which has no Avalonia equivalent.
      OverlayWindow.OnPaletteReplaceRequested/CurrentEffectivePalette/UpdatePalette mirror WPF's own
      persistence pattern (PaletteColors written immediately via SettingsStore). One deliberate wire
      deviation: ToolbarControl.PaletteReplaceRequested carries (index, Color) instead of WPF's
      index-only shape, because the Flyout is anchored async UI only the control holding the swatch
      can show, unlike WPF's blocking modal dialog OverlayWindow itself could invoke. Size: the
      3-dot StrokeWidthPanel is gone; SizeComboBox is a real Avalonia IsEditable ComboBox (px for
      drawing tools, pt for Text) driven by the ported SizeInput's clamp/parse/format/presets,
      wired the same way WPF's does (commit on Enter/focus-loss via IsKeyboardFocusWithinProperty,
      revert on Esc, apply-and-return-focus on a preset pick). The wheel handler's fall-through tail
      (OverlayWindow.xaml.cs:2382-2391) - pre-dialing the DEFAULT stroke/font size for the next
      shape when nothing is selected/mid-drawn - was also completed here (item 07 had stopped short
      of it), now syncing the toolbar's own size box on every wheel-driven size change everywhere in
      the handler. Text style: AnnotationShape/AnnotationLayer gained TextFontFamily/TextBold/
      TextItalic (Clone, ShapeContentEquals, CommitText, and Draw's Typeface all updated) mirroring
      WPF's AnnotationLayer.cs:61-84 exactly; OverlayWindow gained the _textFontFamily/_textFontSize
      /_textBold/_textItalic fields WPF has always had (seeded from RoeSnipSettings, previously
      entirely absent from this port), wired through BeginTextEditor/CommitActiveTextEditor and the
      toolbar's new FontSizeSelected/BoldToggled/ItalicToggled/FontFamilySelected events exactly
      like WPF's ShowToolbar wiring. The font-family ComboBox lists FontManager.Current.SystemFonts
      (Avalonia's FontFamily.Name is already the best cross-platform display name - no
      XmlLanguage/FamilyNames localization lookup needed, that was WPF-specific plumbing); the
      per-row live "AaBb" font preview WPF's FontFamilyItemTemplate renders was deliberately not
      ported (plain text labels only) - cosmetic-only simplification, noted rather than gold-plated.
      Redo: a fixed-position sibling of Undo (both in the Row-1 Auto|*|Auto Grid's right column,
      same as WPF), wired to AnnotationLayer.Redo(); SetHistoryState grays both from the existing
      HistoryChanged event (item 05). Restructured ToolbarControl.axaml into WPF's exact 3-row shape
      (tools+size | undo+redo; palette | Copy/Save/SaveHdr/Cancel; collapsed text-style row) without
      touching Record/Share (items 21/12's territory - no placeholders added) or the existing Avalonia
      flat-dark styling (the RL design-token system WPF's ToolbarControl.xaml carries is item 16's
      job, not this one's). Build + full test suite green (863 tests: 482 WPF + 260 Core + 116 App +
      5 Platform.Windows - +46 in App.Tests: ported SwatchPaletteTests/SizeInputTests verbatim
      against this port's own copies, plus a small AnnotationShapeTextStyleTests for the new shape
      fields). Live-verified on Windows: started a standalone --automation instance (killed after),
      triggered the overlay, selected a region, and screenshotted (includeExcluded) to confirm the
      toolbar renders the 2 visible rows correctly (9 tool icons, "4px" size box with chevron,
      grayed Undo+Redo, the 10-swatch palette, Copy/Save/SaveHDR/Cancel) with the Text-tool-only
      third row correctly collapsed; real click-drag interaction with the size box/palette
      right-click/text-style row has no automation-pipe surface to drive it and remains an
      interactive-session verification gap, same category as item 07's own note. No linux/mac
      degradation - this is pure UI/rendering/model logic with no OS-specific behavior; the font
      list naturally differs per OS (FontManager.Current.SystemFonts enumerates whatever's actually
      installed there), which is correct behavior, not a gap.
- [x] 09-spanning-selection: Multi-monitor spanning selection (SpanningSelectionMath to Core,
      per-window distribution, real-edge handles) plus the spanning HDR .jxr export. (XL)
      SpanningSelectionMath.cs ported verbatim (Distribute/ComputeVirtualDesktopBounds/
      ClampToVirtualDesktop/SlideToBounds/ApplyResize + SelectionEdges/SpanningHit/
      SpanningDistribution) into RoeSnip.Core.Overlay, with SelectionHandle moved there too (was
      App-only) so both ports' adorners and the shared resize math reference one enum; 20 unit
      tests ported into RoeSnip.Core.Tests, all passing with no WPF Window involved. Reworked
      OverlayController.OverlaySession off the one-monitor model: session-level `_spanningVirtual`/
      `_spanningPrimaryWindow`, `OnSpanningCandidate` (the shared distribute+redistribute primitive
      every NewSelection/SpanningResize/SpanningMove drag funnels through), `FinalizeNewSelectionDrag`,
      `RenderSpanningSelection` (byte-composite of already-tone-mapped per-window crops, opaque-black
      gap fill), `ConfirmSpanningAsync`, spanning-aware `GetSelectionForAutomation`/
      `SetSelectionForAutomation`/`ConfirmSaveForAutomation`. OverlayWindow gained `SpanningResize`/
      `SpanningMove` drag modes (hit-tested through `SelectionAdorner.HitTestHandle`, gated by
      `RealEdges` so a handle only appears on a genuine selection edge, never a monitor-boundary
      clip), `SetSpanningLocalSelection`/`NotifySpanningDragEnded`, toolbar suppression during a live
      spanning drag on non-owner windows. `SelectionAdorner` gained `RealEdges`/`SuppressBadge`/
      `OverrideSizeLabel`. `ToolbarControl.SetSpanningMode` collapses the tool/undo-redo/palette rows
      while spanning (Copy/Save/Save HDR/Cancel stay live). HDR: `JxrWriter.WriteSpanning`/
      `BuildSpanningFloatBuffer` ported into RoeSnip.Platform.Windows (stitches each contributing
      monitor's raw scRGB crop via `ReadPixelScRgb`, linear-black gap fill, same WIC 128bppRGBAFloat
      encode `Write` uses), a new `RoeSnip.Core.Capture.SpanningFrameCrop` type (Core, not App, so
      Platform.Windows can reference it without depending on App), `AppComposition.
      WriteHdrExportSpanning` hook wired in `Program.RegisterPlatformHooks` alongside the existing
      single-monitor hook, and the HDR-export branch in `RunCaptureFlowAsync` now branches on
      `OverlayResult.SpanningVirtualSelectionPx`. 4 new WIC round-trip tests
      (`JxrSpanningRoundTripTests.cs`, ported into `RoeSnip.Platform.Windows.Tests`) cover headroom
      survival across two monitors' offsets, the gap fill, a degenerate Bgra8Srgb crop, and the
      out-of-bounds-crop throw. Build + full solution test suite green (887 tests: 482 WPF +
      280 Core + 116 App + 9 Platform.Windows). Live-verified on Windows via the automation pipe
      against this machine's real 3-monitor HDR layout (a standalone `--automation` instance started
      and killed by this item's own session): `select` with a rect straddling the portrait DISPLAY1/
      landscape DISPLAY3 seam echoed back the full unclipped virtual rect (not a per-window slice),
      `confirm copy`/`confirm save` produced a correctly-dimensioned (600x400) stitched PNG, and
      (after restarting the standalone instance with `AutoSaveHdrCopy` temporarily flipped in its own
      settings.json, then restored byte-for-byte afterward) a spanning `.jxr` was written alongside
      the PNG confirming the HDR hook fires end to end. Record (MP4/GIF) for a spanning selection was
      NOT ported - RoeSnip.App has no Recording subsystem at all yet (a separate, not-yet-landed
      item), so there is nothing for a spanning selection to integrate with; this mirrors the WPF
      app's own history where spanning-record required its own separate `spanning-recording` work
      track. Non-Windows (linux/mac net8.0 TFM): spanning SDR selection/render/Copy/Save all build
      and run identically (no OS-specific code in the distribute/render path); spanning HDR save
      stays reported "not available on this platform/build" via the existing `WriteHdrExportSpanning
      is null` branch, exactly as the single-monitor HDR path already degrades - no new gap
      introduced. Mixed-DPI is untested (this machine is all-96-DPI), matching the WPF reference's
      own documented v1 cut.
- [x] 10-capture-hot-path-perf: WGC capturer pre-provisioning/caching/keepalive/Prewarm in
      Platform.Windows plus the ToneMapper LUT + AVX2 fast path (with reuseOutput) in Core,
      byte-identical to the scalar reference. (L)
      Platform.Windows/WgcCapturer.cs ported verbatim from src/RoeSnip/Capture/WgcCapturer.cs:
      per-monitor MonitorSlot cache (device + GraphicsCaptureItem reused, session/framepool
      created fresh per capture so the yellow border never persists), retry-once-on-failure
      against freshly provisioned resources, a 10s background keepalive timer that proactively
      re-provisions a TDR-dead cached device off the hot path, `Prewarm(monitor, throwawayFrame)`
      and `TrimCachedDeviceMemory()` static hooks for item 17's warmup/IdleMemoryTrimmer to call
      once landed. Mechanical adaptation only: HMONITOR comes from
      `MonitorEnumerator.ParseHMonitor` (Core's MonitorInfo carries BackendKey, not a raw handle)
      instead of being stored directly. Windows-only file (Platform.Windows) - no linux/mac
      degradation to note; WGC/DXGI have no equivalent on those OSes and their own capturers are
      unaffected.
      Core/Color/ToneMapper.cs ported verbatim from src/RoeSnip/Color/ToneMapper.cs: per-scale
      65536-entry LUTs (Linear/Encoded), AVX2-vectorized frame-max scan with an exact FP16->FP32
      widening and scalar NaN-block fallback, and the `reuseOutput` overload for item 20's
      recording cadence. One behavioral generalization carried over from the existing Core port:
      the scale step reads `1.0 / frame.SdrWhiteInBufferUnits` instead of the WPF app's hardcoded
      `80.0 / Monitor.SdrWhiteNits` (algebraically identical on Windows, correct for macOS EDR).
      The AVX2 path now runtime-checks both `Avx2.IsSupported` and
      `Vector256.IsHardwareAccelerated` (WPF only checked the former) so the scalar MaxScalarPixels
      loop is what actually ships on the arm64 macOS target; MapToSdrScalar stays byte-identical
      on every platform since it has no SIMD in it. New ToneMapperEquivalenceTests.cs in
      RoeSnip.Core.Tests (ported from tests/RoeSnip.Tests/ToneMapperEquivalenceTests.cs, plus one
      new EDR-convention case and one reuseOutput case) proves optimized == scalar byte-for-byte
      across pass-through, shoulder, adversarial bit-pattern, and full 1440p frames; all green on
      this (x64) machine, and structurally correct (pure runtime IsSupported branching, no
      platform-conditional compilation) for the arm64 fallback.
- [x] 11-sharing-core: Move the Sharing subsystem (ProviderSpec, ShareManager, catalog,
      template/url extraction) into RoeSnip.Core, rewrite ShareTestImage without
      System.Drawing, retarget WPF, add the settings fields. (L)
      Moved all 9 src/RoeSnip/Sharing/*.cs files into RoeSnip.Core/Sharing (namespace
      RoeSnip.Core.Sharing, mirroring the Capture/Color/Imaging extraction pattern), deleted the
      WPF originals, and retargeted every WPF call site (Program.cs, App/SettingsWindow.xaml.cs,
      App/ShareProvidersWindow.xaml.cs, App/ShareProviderEditWindow.xaml.cs,
      Overlay/OverlayController.cs, Overlay/OverlayWindow.xaml.cs,
      Recording/RecordingController.cs) onto the Core copies - one implementation, zero
      duplication. One deliberate API change while porting: ShareManager.EffectiveConfigs/
      ResolveDefault now take the ShareProviders list / DefaultShareProviderId directly instead
      of a whole RoeSnipSettings object - a shared Core facade can't depend on either app's own
      settings record shape (the WPF RoeSnipSettings in Program.cs and RoeSnip.Core.Settings.
      RoeSnipSettings are two distinct records by design, per the two-settings-files split), so
      every call site now passes settings.ShareProviders/settings.DefaultShareProviderId
      explicitly; behavior (default-resolution order, fallback rules) is unchanged.
      2026-07 follow-up: ShareProviderCatalog.EffectiveConfigs now returns built-ins in fixed
      BuiltIns catalog order (persisted row or fresh placeholder filling each slot) with customs
      appended after in persisted order, instead of persisted-first-then-placeholders - fixes a
      bug shared by both apps where enabling/configuring a provider for the first time jumped it
      to the top of every picker (ShareProvidersWindow, SettingsWindow default combo, overlay
      Share dropdown). Core-only fix, both apps get it automatically. ShareTestImage
      was rewritten against Core's own SdrImage + SkiaSharp PngWriter (a per-pixel diagonal
      gradient) instead of System.Drawing/GDI+ (Windows-only since .NET 7, incompatible with
      Core's portable net8.0 TFM) - not pixel-identical to the old GDI+ output, but produces the
      same 32x32 fully-opaque gradient PNG shape the Test button's real upload pipeline needs; a
      valid decodable PNG is the only actual contract (see that class' own doc comment). Added
      ShareProviders (List<Sharing.ShareProviderConfig>) and DefaultShareProviderId to
      RoeSnip.Core.Settings.RoeSnipSettings - item 01's JsonStringEnumConverter (added ahead of
      time for exactly this) makes ShareUploadKind/ResponseUrlMode persist as JSON strings, same
      as the WPF settings file. The WPF RoeSnipSettings record itself (Program.cs) was left
      untouched apart from retargeting its ShareProviders field's element type from the
      now-deleted RoeSnip.Sharing.ShareProviderConfig to RoeSnip.Core.Sharing.ShareProviderConfig
      - an unavoidable consequence of deleting the duplicate, not a settings-shape/schema change;
      the two apps' settings.json files remain fully independent. Ported all 6 WPF Sharing test
      files (63 test methods: ProviderSpecShareProviderTests, ResponseUrlExtractorTests,
      ShareManagerTests, ShareProviderCatalogTests, ShareProviderSettingsPersistenceTests,
      TemplateExpanderTests) into RoeSnip.Core.Tests/Sharing verbatim except ShareManagerTests
      (rewritten against the new list/id-based ShareManager signature) and
      ShareProviderSettingsPersistenceTests (now round-trips RoeSnip.Core.Settings.RoeSnipSettings
      via Core's own SettingsStore instead of the WPF one); added ShareTestImageTests (2 new
      tests: decodable 32x32 PNG, opaque + genuinely gradiented) - 65 Sharing tests total now
      live in RoeSnip.Core.Tests/Sharing. SettingsTests.cs's two whole-record round-trip tests
      were extended to neutralize the new ShareProviders list field the same way they already do
      for RecentPickedColors/CustomColors/PaletteColors (List<T> reference-equality quirk, not a
      regression). Build + full solution test suite green (902 tests: 419 RoeSnip.Tests + 358
      Core.Tests + 116 App.Tests + 9 Platform.Windows.Tests). No linux/mac degradation: the whole
      Sharing subsystem is pure BCL (HttpClient,
      System.Text.Json, System.Text.RegularExpressions) plus Core's own portable SkiaSharp-backed
      imaging - it already builds and behaves identically on every OS RoeSnip.Core targets. No UI
      wiring changed in RoeSnip.App (still has no Sharing surface) - that is item 12's job.
- [x] 12-sharing-ui: Provider management windows, Settings entry point, and the overlay
      Share split button + per-provider dropdown wired into OverlayController upload
      flows. (M)
      Ported ShareProvidersWindow (master list, code-built rows, Enabled toggle persists
      immediately, Configure.../Custom... open the edit window) and ShareProviderEditWindow
      (per-provider ConfigFields form, real Test button via ShareTestImage/ShareManager) to
      Avalonia - Avalonia has no synchronous ShowDialog (it's a Task), so the WPF "ShowDialog();
      RefreshList();" straight line became an awaited OpenEditWindow; no PasswordBox (TextBox.
      PasswordChar instead); no MessageBox (an inline ValidationErrorText for the Save-endpoint
      guard, a small owned Yes/No dialog for Remove, mirroring TrayApp's own precedent). Settings
      window gained a "Sharing" section (default-provider combo + Providers... button) with the
      same _current/_original split the WPF window uses so ShareProvidersWindow's immediate
      self-persist is picked up on close without discarding this window's own in-progress edits.
      ToolbarControl gained the Share split button (default-provider click + a separately
      always-visible, DISABLED-not-hidden chevron dropdown when zero providers are configured,
      preserving d8fa815) via a MenuFlyout (Avalonia's Popup-rooted dropdown - OverlayWindow's
      existing item-08 popup-safe IsWithin walk already covers it, no extra plumbing needed).
      Ported OverlayController.ShareCurrentSelection/ShareToSpecificProvider verbatim (render
      through the same RenderSelectionWithAnnotations/RenderSpanningSelection path Copy uses,
      resolve the provider against the SAME OverlayWindow.LiveSettings snapshot the dropdown was
      populated from, detached ShareManager.UploadAsync, URL to clipboard via
      ClipboardService.TryCopyTextAsync, tray balloon via a new ITrayNotifier.
      ShowShareUploadedBalloon, overlay stays open through the whole upload) - Dispatcher.
      BeginInvoke became Dispatcher.UIThread.Post (this session runs on the Avalonia UI thread
      already, but the upload's continuation resumes on a thread-pool thread after
      ConfigureAwait(false)). Also wired the `--auto confirm share` automation action (WPF already
      had it; this port's own automation harness had explicitly deferred it pending this item)  - 
      AutomationProtocol.ValidateArgs and OverlaySession.ConfirmForAutomation both updated, plus
      the one AutomationProtocolTests case that asserted the old rejection is now a positive test.
      Verified live via the --auto pipe (own automation-enabled instance, own AppData profile,
      started and killed by this item's own session, never the user's real resident): toolbar
      Share button/chevron render disabled with zero providers configured (screenshot), enable
      once a settings.json ShareProviders entry is added and the resident restarted (screenshot),
      go busy mid-upload and re-enable after a real (deliberately failing - example.invalid) HTTP
      attempt, `confirm action:share` with no provider configured surfaces "Share failed: no share
      provider is configured." without closing the overlay, SettingsWindow's new Sharing section
      renders with the disabled "No provider configured yet" combo. ShareProvidersWindow/
      ShareProviderEditWindow's own rendering was not driven interactively (would need synthetic
      mouse/keyboard input this session avoided per the no-synthetic-input rule) - verified via
      build/compile of both TFMs plus code review instead, matching the WPF app's own item-11
      precedent of "unit tests only, no live UI" for these exact two windows. Build + full
      solution test suite green (902 tests unchanged in count: one AutomationProtocolTests case
      renamed from a rejection assertion to an acceptance assertion, no net new/removed test). No
      linux/mac degradation: Sharing/* is pure BCL already portable via item 11; this item's own
      UI (ToolbarControl, the two new windows, OverlayController) is ordinary Avalonia control code
      with no OS-specific branches.
      2026-07-15 follow-up (two bugfixes, both apps): (a) ShareResultWindow's Copy button now
      closes the toast after copying (was copy-only, requiring a separate manual dismiss). (b) the
      toast is now positioned on the CAPTURE monitor's work area instead of always the primary
      one - ShareFlowPresenter.StartUpload/ShareResultWindow's constructor both gained a
      MonitorInfo parameter, threaded from the 4 call sites (toolbar Share on both apps' toolbar
      windows; RequestShare/BeginShareHandoff on both apps' recording sessions - the Avalonia
      RecordingShareHandoff record gained a Monitor field). Avalonia resolves the monitor via the
      same Screens.All bounds-match OverlayWindow.TryPlaceOnScreen already uses, falling back to
      Screens.Primary if nothing matches (e.g. unplugged between capture and toast); WPF resolves
      it directly via the passed MonitorInfo.HMonitor instead of MonitorFromPoint(...,
      MONITOR_DEFAULTTOPRIMARY).
      2026-07-15 follow-up (drag-to-move toolbar, both apps): the whole toolbar can now be dragged
      to a new spot by grabbing any empty part of its chrome (panel background/dividers/spacing),
      which shows a SizeAll cursor. New DragMode.ToolbarMove: OnPreview(Mouse|Pointer)Pressed's
      existing toolbar-hit branch starts it only when the press lands on chrome, gated by a new
      ToolbarControl.IsDraggableChrome (walks up from the hit element; any Button/ToggleButton/
      ComboBox/TextBox/MenuItem ancestor => not draggable, so no control's own click is stolen).
      The move handler repositions the toolbar live (Canvas.Left/Top) clamped fully inside the
      window, and sets _toolbarManuallyPlaced so UpdateToolbarPlacement pins it at
      _manualToolbarLeft/Top (still re-clamped into view) instead of re-anchoring under the
      selection; reset on ClearSelection and at both NewSelection drag starts so a fresh snip
      re-anchors normally. Avalonia matched IsDraggableChrome via Button-or-ToggleButton (its
      ButtonBase isn't in the imported namespaces) rather than WPF's ButtonBase; otherwise 1:1.
- [x] 13-install-self-update: Single-instance replace-on-run takeover (InstanceSignal.Exit),
      Windows install-to-LOCALAPPDATA + GitHub Releases self-update (own asset name, swap
      discipline, ApplyUpdateLock, idle gate, --self-update-now), version surfaced in
      About/tooltip, passive new-version notice on Linux/macOS. (XL)
      SingleInstance.cs gained InstanceSignal.Exit + TryTakeOver (WPF TrayApp.cs:75-92 semantics):
      a plain (no-flag) launch now sends Exit and waits up to 3s for the mutex before force-
      terminating as a last resort, replacing the old (buggy) behavior where a bare relaunch
      signalled TriggerCapture at the OLD process and exited. An explicit CLI verb ("capture"/
      "settings") still just signals the resident without replacing it - RunResident branches on
      InstanceSignal.None specifically. KillOtherInstances discriminates candidates by their own
      MainModule exe path (matching either this process's own path or UpdateManager.InstalledExePath),
      NEVER by process name - RoeSnip.App's AssemblyName is "RoeSnip", identical to the WPF app's,
      so Process.GetProcessesByName("RoeSnip") returns both products' processes on a machine
      running both; a by-name kill would have murdered the user's separate WPF resident.
      AppShell/UpdateManager.cs (new) ported from src/RoeSnip/App/UpdateManager.cs: installs to
      %LOCALAPPDATA%\RoeSnip.App (distinct from the WPF app's \RoeSnip), Run key value
      "RoeSnip.App" (matches StartupManager's own value name), the same .old/.new atomic swap +
      pending-source-cleanup-marker discipline, and the same static ApplyUpdateLock serializing
      concurrent triggers. Portable/Windows-only split: CurrentVersion(Text)/InstallExists/
      IsInstalled/CheckForUpdateAsync/ParseUpdateInfo compile and run on every OS (no
      [SupportedOSPlatform] - an Assembly version read and a GET to the GitHub API are OS-agnostic);
      Install/ApplyUpdateAsync/CleanupStale*/ProcessPendingSourceCleanup are attributed
      windows-only and TrayApp only ever calls them behind `OperatingSystem.IsWindows()`. Release
      asset name is "RoeSnipApp-win-x64.exe" - deliberately NOT "RoeSnip.exe" (the WPF app's own
      asset); ParseUpdateInfo's `requireWindowsAsset` gate refuses to report an update on Windows
      when that exact asset is missing from the release (mirrors the WPF reference's original
      all-or-nothing gate), while the Linux/macOS passive-notice caller passes false and gets a
      notice from Version/ReleaseUrl alone, never touching DownloadUrl. release.yml's build-windows
      job now also publishes+renames+uploads this asset (win-x64.pubxml, same SelfContained/
      PublishSingleFile/ReadyToRun-off shape as the WPF app's own profile); the prep job bumps both
      apps' <Version> together so one release covers both. Program.cs gained
      AppComposition.IsCaptureBusy (portable poll of the existing s_captureInProgress flag) for the
      self-updater's beforeLaunch idle gate - WaitForIdleAsync polls it every 15s, same shape as
      the WPF reference's CaptureGate/RecordingController poll; a comment flags that once Recording
      lands (item 20) this gate must also poll its own "active" flag. Tray menu on Windows: "Install
      RoeSnip" gated on !InstallExists (evaluated once at menu-build time, same as WPF), "Check for
      updates" always present, both wired via named method-group handlers (not inline lambdas) so
      the platform-compat analyzer can see the Windows-only calls are genuinely guarded - an inline
      lambda closure hides the enclosing `if (OperatingSystem.IsWindows())` from CA1416's flow
      analysis, which cost real (now-fixed) warnings during this item. --self-update-now added to
      Program.cs's HiddenFlags allowlist, intercepted in TrayApp.Run before any single-instance
      machinery, exactly like the WPF reference. Version (item 13c): CurrentVersionText now in the
      tray tooltip and About text on every OS (RoeSnip.App.csproj gained a matching <Version>
      element, none existed before this item). Linux/macOS (item 13d): CheckForNewVersionPassivelyAsync
      runs at startup unconditionally (no InstallExists/IsInstalled gating - those are Windows-only
      concepts), shows a toast linking straight to the GitHub release page on click, never
      auto-applies or offers an Install/Check-for-updates menu item - accepted limitation, already
      listed below. Tests: 20 new UpdateManagerTests.cs cases exercise ParseUpdateInfo's full
      gating matrix (newer/same/older version, v-prefix/bare-tag parsing, missing tag_name,
      unparseable version, Windows-asset-required vs. not-required, case-insensitive asset name
      matching, the "must not match the WPF app's own RoeSnip.exe asset" regression case, html_url
      vs. constructed-fallback release URL, InstallDir identity, CurrentVersionText's no-revision
      shape) with zero network/OS dependency - `requireWindowsAsset` is an explicit parameter
      (rather than reading OperatingSystem.IsWindows() internally) specifically so both the Windows
      and the Linux/macOS-passive-notice code paths are testable from this one Windows-hosted test
      project. The install/registry/exe-swap mutation paths are reviewed by eye, not unit-tested,
      matching the WPF reference's own documented precedent (mutates the real registry/filesystem,
      talks to a real HTTP endpoint). Build + full solution test suite green (919 tests: 419
      RoeSnip.Tests + 358 Core.Tests + 133 App.Tests + 9 Platform.Windows.Tests - +17 net new in
      App.Tests vs. item 12's count). Live-verified on Windows, this machine, standalone instances
      started and killed by this item's own session (never the user's real resident, confirmed none
      running before/after): (1) replace-on-run - started instance A with --automation (probed live
      over its automation pipe to confirm residency), then launched a PLAIN instance B with no args;
      within 4s A's PID had exited and B alone remained resident, and a follow-up pipe probe against
      B timed out (confirming B is genuinely a fresh non-automation resident, not a leftover A).
      (2) The real download+atomic-swap discipline - published two distinct self-contained
      single-file win-x64 builds (v1.0.0 "old", v2.0.0 "new"), seeded %LOCALAPPDATA%\RoeSnip.App
      with the old build, served the new build's bytes from a local loopback HTTP listener (never
      the real GitHub API, nothing pushed), and called UpdateManager.ApplyUpdateAsync directly
      against that URL: the installed exe's SHA-256 matched the new build exactly afterward, the
      swapped-out old exe was atomically renamed to .old, Process.Start actually launched the new
      exe as a real running process from the installed path (confirming the published single-file
      asset format is genuinely runnable end to end, not just byte-swapped), and that new process's
      own startup then cleaned up the .old file itself (CleanupStaleUpdateFiles firing correctly on
      the newly-launched build). All test artifacts (install dir, settings dir, HKCU Run key
      absence, spawned process) were verified clean and removed afterward. NOT separately exercised
      live: the single combined scenario of an actual resident calling ApplyUpdateAsync on itself
      and handing off via replace-on-run in one continuous run - the two pieces above independently
      prove each half (replace-on-run takeover; real HTTP download+swap+successful relaunch) and
      their interplay is a straightforward composition of both, reviewed by eye rather than staged
      live, since the real trigger path (CheckForUpdatesOnStartupAsync hitting the real GitHub API)
      cannot be exercised without either a live published release with this exact asset name or
      debug-only URL-injection plumbing, both out of scope here. --self-update-now was not driven
      live for the same reason (it always calls the real GitHub API, never a mock).
      2026-07 update (periodic-loops-ui-and-live-verify): the startup-only check above almost
      never actually delivers an update for a long-lived tray resident (weeks between launches),
      so CheckForUpdatesOnStartupAsync was renamed CheckForUpdatesAndAutoApplyAsync and became one
      iteration of a periodic RunUpdateLoopAsync (Windows) / RunPassiveNoticeLoopAsync (Linux/
      macOS) - same shape on both apps: wake every minute, re-read the user-configurable
      UpdateCheckFrequency setting live, check once the configured interval (plus jitter, up to
      5 min) has elapsed, awaited inline so a check parked in the idle gate cannot pile up behind
      ApplyUpdateLock. Network cost stays flat: RoeSnip.Core/Updates/GitHubLatestReleaseClient.cs
      wraps the GitHub releases/latest call in a conditional GET (If-None-Match/ETag), so a
      steady-state periodic check is a free 304 that does not count against the unauthenticated
      rate limit; the ETag is committed only when a check concluded "no update" (never when an
      update was found but its apply then failed), so a failed apply always gets a real retry on
      the next tick instead of silently 304'ing forever. The fallback toast/balloon (Windows) and
      the passive new-version notice (Linux/macOS) are both now latched to once per release
      version so an hourly retry of a persistent failure, or an hourly re-check on Linux/macOS,
      cannot turn into notification spam - the underlying retries/re-checks keep happening
      regardless. Settings gained a "Check for updates" combo (both apps) bound to
      UpdateCheckFrequency, deferred-save like the rest of the window, with a portable/dev hint on
      Windows and a "downloads stay manual" hint on Linux/macOS. Live-verified on the Avalonia
      app's install dir only (WPF's resident is off-limits - see this repo's standing rule; no
      admin rights were available in this environment for the hosts-file/firewall trick the design
      called for, so the network-blackhole choreography was substituted with direct timing proof
      instead): a v1.0.0 build seeded into %LOCALAPPDATA%\RoeSnip.App with UpdateCheckFrequency set
      to the hidden EveryMinute dev value auto-updated itself to the real latest release on its
      startup check (iteration zero), confirming the whole download/swap/relaunch pipeline still
      works unchanged. A fresh run of the now-current build was then observed via stderr with a
      temporary diagnostic build (5s wake cadence instead of 1 minute, otherwise byte-identical
      loop/threshold logic, reverted before committing) to directly confirm two consecutive
      periodic ticks land back-to-back at the expected interval-plus-jitter spacing and both log
      the quiet "up to date (304)" line, and that setting UpdateCheckFrequency to StartupOnly makes
      every subsequent wake a permanent no-op (interval resolves to null forever, confirmed over
      several wakes). A final run of the unmodified, non-diagnostic build with the real 1-minute
      wake cadence then reproduced the same "up to date (304)" line at its expected ~2-minute mark,
      closing the loop against production code. The live in-process Settings-Save reconfigure path
      itself (_settings reassigned by the onSaved callback, read fresh by the loop every wake) was
      not exercised via an actual UI click - this repo's standing automation rule rules out
      synthetic mouse/UIA input, and no Settings-specific automation command exists - so that half
      is verified by code inspection only (a plain instance-field reassignment/read, the same
      shape TrayApp already uses for its hotkey re-registration).
- [x] 14-shell-parity-batch: Hotkey rebind fixes (suspend live hotkey, PrintScreen
      keyup-only capture, real key names), WM_SETTINGCHANGE broadcast after the PrtScr
      consent registry write, competing-screenshot-tool startup warning, ColorPickerEnabled
      toggle, .ico tray/window branding. (M)
      - SettingsWindow now takes suspendGlobalHotkey/resumeGlobalHotkey callbacks from TrayApp
        (Unregister/Register on the same HotkeyManager instance, not Dispose), suspended on
        Change click and resumed on commit or window close - same Bugs 2/5 fix shape as WPF.
        Added an OnKeyUp override (Key.Snapshot only) alongside OnKeyDown, both funneling into
        one CommitCapturedKey, for the PrintScreen keyup-only quirk.
      - DescribeVirtualKey moved to a new public HotkeyDisplayFormat class (testable without an
        InternalsVisibleTo edit, matching this codebase's convention) and inverts
        HotkeyManager.VirtualKeyToKeyCode's own SharpHook KeyCode names (stripping the "Vc"
        prefix) instead of P/Invoking GetKeyNameText, which this port has no HWND to hang off -
        raw hex remains the last-resort fallback for an unmapped vk.
      - ResolvePrintScreenConsentAsync now broadcasts WM_SETTINGCHANGE (Windows-only P/Invoke,
        [SupportedOSPlatform("windows")]) after writing PrintScreenKeyForSnippingEnabled=0, same
        as the WPF app.
      - WarnIfPrintScreenConflict ported verbatim (same KnownPrintScreenApps list) and called
        once at startup after the hotkey is (re)armed; surfaces via the existing toast
        (isError:true) since Avalonia's TrayIcon has no balloon-icon-kind API to distinguish a
        warning from an error.
      - ColorPickerCheckBox added to SettingsWindow.axaml/.axaml.cs (load + save), same copy as
        WPF; the feature itself still arrives in item 22.
      - Assets/roesnip.ico copied into RoeSnip.App as an AvaloniaResource; a cached AppIcon
        (avares:// load, falling back to the existing procedural glyph on any failure) is now
        used for the tray icon and the Settings/About/toast windows.
      - Verified live on this machine: a standalone `--automation` RoeSnip.App instance (never
        the user's resident) opened Settings via the CLI verb; a real-desktop screenshot
        confirmed the ColorPicker checkbox text, the "PrintScreen" hotkey display text (proving
        HotkeyDisplayFormat's inverted-table lookup), and the bundled .ico rendering correctly in
        the window's titlebar (not the procedural fallback) - decoded byte-for-byte the same
        orange/black glyph as the source .ico. The instance was killed immediately after
        (verified no RoeSnip process left running).
      - NOT verified live: actually pressing the physical PrintScreen key to exercise the
        OnKeyUp capture path. This port's HotkeyManager uses a SharpHook global hook, not
        RegisterHotKey - it does not claim/consume the key - but this machine's frozen WPF
        RoeSnip app (when resident) DOES use RegisterHotKey for a real bare-PrintScreen binding,
        so a synthetic PrtScr keypress risks firing that app's actual capture flow if it were
        ever resident, which the hard rule against signalling the user's resident processes
        forbids. Verified instead via the DescribeVirtualKey/DescribeHotkey unit tests
        (tests/RoeSnip.App.Tests/HotkeyDisplayFormatTests.cs) plus code review against the WPF
        reference this was ported from line-for-line - the usual route for windows outside
        the automation pipe's reach.
- [x] 15-elevated-startup: Port ElevationManager (schtasks run-at-logon task via one-time
      UAC, error relay file, Settings checkbox + status text, hidden CLI verbs); hidden
      entirely on non-Windows. (L)
      - AppShell/ElevationManager.cs: token-elevation check, schtasks /create /delete /query,
        the cross-process error-relay temp file, and the two hidden CLI verbs
        (RunEnableElevatedStartupCli/RunDisableElevatedStartupCli), ported line-for-line from
        src/RoeSnip/App/ElevationManager.cs. DELIBERATE deviation: TaskName is "RoeSnip.App"
        (not the WPF app's "RoeSnip") and the relay file is "RoeSnip.App-elevate-error.txt" -
        same per-app-identity split as StartupManager's Run-key value name and UpdateManager's
        install dir, so both apps' Scheduled Tasks/UAC round-trips can never collide.
      - Program.cs intercepts --enable-elevated-startup/--disable-elevated-startup directly in
        Main, before any single-instance machinery - same placement as the WPF app's own
        Program.cs - so a runas-relaunched child never gets routed through CliOptions.Parse or
        RunTray's own hidden-flag allowlist (that allowlist is for tray-launch-compatible flags
        like --automation; these two are one-shot verbs that must exit immediately instead).
      - The elevated exe path prefers UpdateManager.InstalledExePath when item 13's install
        exists, else Environment.ProcessPath (ElevationManager.ResolveTargetExePath, unit
        tested - the one pure/portable slice of this class, everything else code-reviewed
        rather than unit-tested per the same call StartupManager's own doc comment already
        makes).
      - SettingsWindow: "Run as administrator" checkbox (in-process toggle when already
        elevated, else a runas relaunch with the matching hidden verb, awaited via
        Process.WaitForExitAsync), elevation status text, and a "Restart elevated now" button
        - plus the WPF app's own post-enable "restart now?" prompt, reusing TrayApp's
        ShowYesNoDialogAsync (made internal for this). Avalonia's CheckBox has one
        IsCheckedChanged event instead of WPF's separate Checked/Unchecked, so the two WPF
        handlers collapse into one. The Run-key/task interplay (task installed -> Run key
        stays cleared, "Start with Windows" shown checked+disabled with a hint) is ported
        unchanged, including SaveButton_Click's own re-check of IsElevatedTaskInstalled.
      - Linux/macOS: ElevatedStartupSection.IsVisible is set in code-behind based on
        OperatingSystem.IsWindows() - the whole section is HIDDEN, not just disabled, since
        Scheduled Tasks and UIPI have no portable equivalent. Accepted limitation.
      - Verified live on this machine: `dotnet build`/`dotnet test` green (whole solution,
        including the untouched WPF app); `schtasks /query /tn "RoeSnip.App"` confirmed absent
        before and after; running the built RoeSnip.exe directly with
        --enable-elevated-startup and --disable-elevated-startup (both unelevated, no UAC
        accepted) exercised the real hidden-verb dispatch end to end - each correctly refused
        with the "must be run elevated" message, on both stderr AND the error-relay temp file
        (which was then deleted), and neither call touched the Scheduled Task. NOT verified
        live: the actual UAC-accepted round-trip (schtasks /create succeeding and the task
        appearing) - that needs an interactive secure-desktop consent click this agent has no
        tool access to perform; the code path itself is a line-for-line port of the WPF
        reference's already-shipped, real-world-exercised ElevationManager/SettingsWindow logic.
- [x] 16-visual-parity: Design-token theming (near-black surfaces, one #FF6B35 accent, OLED
      black Settings background) replacing the generic dark palette, plus per-tool
      color/width-aware bitmap cursors. (L)
      Tokens: the WPF reference's full RL* brush set (Overlay/ToolbarControl.xaml:8-70 - text/bg/
      border/ghost/active-tint/danger/panel colors, ONE hot accent #FF6B35 for every primary
      action or active-item tint) ported verbatim into App.axaml's Application.Resources - same
      key names, same hex, so ToolbarControl/SettingsWindow/TrayApp all draw from one shared
      dictionary instead of each XAML file inventing its own grays. ToolbarControl.axaml:
      replaced the old generic palette (#1B1B1D/#3F3F46/#5C9CFF) with the tokens AND the WPF
      style structure they imply - ToggleButton.tool went from a solid-blue-fill checked state to
      WPF's actual recipe (transparent rest, flat ghost-tint hover/press, flat orange TINT plus a
      solid 2px inset accent bar along the bottom edge when checked - structure, not a color-wash,
      carries the selected state, matching design-no-fading-glow-accents); Copy/Save split into
      Button.action-primary (solid #FF6B35 fill, dark-on-primary icon) and Button.action-secondary
      (translucent orange tint + orange icon/border) mirroring WPF's ActionButtonStyle/
      SecondaryActionButtonStyle exactly, with Undo/Redo/SaveHdr/Share/ShareMenu on the quiet
      Button.action (transparent, ghost-tint hover) since WPF reserves the one hot accent for
      exactly Copy+Save, never a third color; Cancel's hover fill and every divider/panel border
      now route through RlDangerHoverBrush/RlBorderStrongBrush/RlPanelBackgroundBrush instead of
      the old literal hex. SettingsWindow.axaml: Window.Background stays a literal #FF000000 (OLED,
      matches WPF SettingsWindow.xaml:9 exactly - deliberately NOT routed through RlBgSecondaryBrush,
      since that near-black CARD tone is for surfaces sitting ON something, not the surface itself);
      every TextBox/ComboBox/CheckBox/Button now themes from the same App.axaml tokens, the
      previously-undefined "accent" class (already referenced by SaveButton's Classes attribute
      but never styled - a latent no-op) got a real local style scoped to this window's own
      Window.Styles (solid #FF6B35 fill), and the muted/dim/error text foregrounds were corrected
      to their EXACT WPF equivalents instead of close-but-wrong guesses: labels now
      RlTextMutedBrush (#A2A2AB, was #9A9A9A), hint/status text now RlTextDimBrush (#71717B, was
      also #9A9A9A), and WaylandHotkeyCaption/ValidationErrorText now RlDangerHoverBrush (#DC2626
      - confirmed as the product's actual "error red" via WPF's own ShareProviderEditWindow
      ErrorBrush, which is the exact same hex; the App's old #FFFF6B6B was a close-but-wrong
      lighter coral). TrayApp's toast (no WPF equivalent to mirror pixel-for-pixel - the WPF app's
      own notifications are native unstyled NotifyIcon balloons - so brought onto the same token
      system instead): background Color.FromRgb(0x2A,0x2A,0x2A) -> RlBgElevatedBrush (#18181D),
      text Brushes.White -> RlTextPrimaryBrush (#EDEDF0, "never pure white"), the info/success
      border's arbitrary blue (0x4A9EFF) -> the one hot accent RlPrimaryGoldBrush, and the error
      border's soft coral (0xC05050) -> the exact RlDangerHoverBrush (#DC2626) - literal Color
      fields (not an Application.Resources lookup) since ShowToast builds its whole visual tree in
      code, matching WPF Recording/RecordingChrome.cs's own convention for in-code color constants.
      Cursors: new Overlay/ToolCursorCache.cs is a line-for-line design port of WPF's
      ToolCursorCache (CursorKey's tool/color/width cache key incl. the None/Text width-zeroing
      normalization, CircleSpec's 1:1 diameter-tracks-stroke-width sizing with the 64x64/label-cap
      overflow rule, the halo-then-tint circle glyph for every stroke tool, the I-beam+serifs+"T"
      glyph for Text) rebuilt on Avalonia's actual primitives instead of WPF's DrawingVisual/GDI
      P/Invoke dance: a tiny detached Control's Render(DrawingContext) override stands in for
      DrawingVisual.RenderOpen(), RenderTargetBitmap.Render rasterizes it (measured/arranged
      off-screen, no live window needed), and Avalonia's own Cursor(IBitmap, PixelPoint)
      constructor replaces WPF's manual CreateDIBSection/CreateIconIndirect/DestroyIcon interop
      entirely - no P/Invoke in this port at all. Same LRU-48 eviction shape as WPF, disposing
      each evicted/torn-down Cursor. Wired into OverlayWindow.UpdateCursor at the exact spot WPF's
      UpdateToolCursor calls GetOrCreate (after the Pixelate-stays-crosshair special case, for
      every other non-Select tool), and _toolCursorCache.Dispose() added alongside the existing
      Closed-time preview-bitmap cleanup. Bitmap cursors are a platform capability, not guaranteed
      on every desktop backend Avalonia might run on - GetOrCreate wraps Build() in try/catch and,
      on first failure, permanently falls back to StandardCursorType.Cross/Ibeam for the rest of
      the session (logged once via Console.Error, never re-attempted or re-spammed per scroll-
      wheel tick) - same idea as WPF's design but WPF's Win32 path essentially never fails, so this
      exact fallback has no WPF equivalent to mirror. CursorKey/CircleSpec's pure sizing/
      normalization logic ported into new App.Tests/ToolCursorCacheTests.cs, verbatim against the
      WPF suite's own cases (rounding, None/Text zeroing, the label-cap boundary, canvas-size cap).
      Actually exercising Build()'s RenderTargetBitmap/Cursor construction in a unit test was
      evaluated and dropped: the only headless-rendering package compatible with this Avalonia
      version (Avalonia.Headless.XUnit 12.0.5) pulls in xunit.v3, which collides (CS0433 duplicate
      Fact/Theory/InlineData types) with the xunit v2 every other test project in this solution
      already standardizes on - forcing that migration for one new test file was judged
      disproportionate to this item's scope, so this class of test was not added.
      Live-verified on Windows: started a standalone --automation instance (killed after, never
      the user's resident), triggered the overlay, made an 800x600 selection, and screenshotted
      (includeExcluded) the toolbar at native resolution, then sampled actual pixel values (not
      just eyeballing the PNG, which was misleadingly smudged by chat-viewer downscaling) -
      confirmed EXACT hex matches: the checked Select tool's tint (44,26,22, i.e. #FF6B35 at
      RlActiveTintBrush's ~12% alpha over the panel) plus a solid (255,107,53) 2px accent bar along
      its bottom edge; Copy solid (255,107,53); Save's translucent secondary fill also exactly
      (43,25,21), matching the same alpha-blend math; the palette row and dividers rendering in
      the new near-black/white-alpha tokens. NOT independently screenshotted: SettingsWindow (no
      automation-pipe entry point opens it - triggering it live would need real tray-menu/UIA
      input this agent's hard rules forbid; the window uses the exact same proven StaticResource-
      into-Application.Resources mechanism as ToolbarControl, just not pixel-verified on its own),
      hover-only states (Cancel's red hover, tool-button hover/press ghost tints, swatch hover ring)
      which need live pointer movement the automation pipe has no command for, and the actual
      custom cursor BITMAP on screen (OS cursor overlays are not composited into a screen-capture
      pipeline built to produce clean, cursor-free screenshots, and the automation protocol has no
      "select annotation tool" command to even reach the AnnotationTool.None-else branch that
      calls GetOrCreate - adding one would be automation-protocol scope, not this item's) - all
      three are interactive-session verification gaps, same category items 07/08
      already carry for click-drag interaction. No linux/mac degradation: every change in this
      item is portable Avalonia (styles/resources/DrawingContext/RenderTargetBitmap/Cursor), no
      Platform.* touched, and the bitmap-cursor try/catch fallback exists specifically so a
      backend that can't do custom cursors degrades to the system cursor instead of crashing.
      Build + full test suite green (974 tests: 419 WPF + 358 Core + 188 App + 9 Platform.Windows
      - +24 in App.Tests for CursorKey/CircleSpec, ported verbatim from the WPF suite).
- [x] 17-perf-startup-idle: Warmup-thread slice of the instant-dim architecture (pre-JIT
      capture/tonemap/encode/window type, WGC Prewarm), IdleMemoryTrimmer port with a
      Platform trim hook, TieredCompilation=false plus publish-profile tuning. (L)
      AppShell/CaptureGate.cs ports the WPF CaptureGate verbatim (TryEnter/Exit/WarmupPending/
      HeldByWarmup/IsBusy) and AppComposition.RunCaptureFlowAsync now shares it instead of a
      private Interlocked flag, including the WarmupPending/HeldByWarmup poll race-fix ported
      from Program.cs:526-542 - a trigger during warmup waits it out instead of being dropped
      or double-paying capture-backend init. AppShell/TrayApp.StartWarmup/RunWarmup ports the
      WPF warmup steps minus the flash-dimmer/overlay-pool ones (item 18, not landed yet - "no
      window parking" is this item's sanctioned scope): monitor enumeration, MapToSdr+PngWriter
      over a synthetic Fp16 frame, real OverlayWindow construction (Measure/Arrange, never
      Show()n), then one real throwaway per-monitor capture holding CaptureGate, with
      WgcCapturer.Prewarm for non-DD-broken monitors behind `#if WINDOWS`. IdleMemoryTrimmer.cs
      ports the WPF Aggressive-collect/WaitForPendingFinalizers/Forced-collect sequence onto
      Avalonia's Dispatcher.UIThread.Post(DispatcherPriority.ApplicationIdle) - Avalonia DOES
      expose ApplicationIdle directly (no need to fall back to Background) - with a
      WgcCapturer.TrimCachedDeviceMemory() platform hook behind `#if WINDOWS` (no-op on Linux/
      macOS, which hold no comparable permanently-warm GPU device cache); scheduled from
      RunWarmup's own finally, AppComposition.RunCaptureFlowAsync's finally, and made
      call-site-safe from any thread (Interlocked coalescing flag, not the WPF reference's
      UI-thread-only bool) since this port's warmup thread calls Schedule() directly.
      TieredCompilation=false added to RoeSnip.App.csproj in this same commit (same WPF
      rationale: warmup front-loads JIT, so tier-0-then-reJIT is pure cost here). Publish
      tuning: win-x64.pubxml gains EnableCompressionInSingleFile=false (already had R2R=false/
      SatelliteResourceLanguages=en); the linux-x64/osx-arm64 release.yml leg (no pubxml, RID
      is matrix-driven) gets the same three properties passed directly. Measured on this
      machine (3 monitors) via the --auto automation pipe, trigger+escape, comparing a git-
      stashed pre-change build against this commit's build: baseline capture-to-overlay was
      250 ms cold (tonemap 23 ms) then 121/126 ms on triggers 2-3 with tonemap BALLOONING to
      97-98 ms per monitor - the exact tiered-JIT re-promotion the WPF reference's own comment
      documents, reproduced live in this port; after warmup+TieredCompilation=false,
      capture-to-overlay was 38 ms then 36 ms with tonemap flat at 8 ms on every trigger, no
      re-promotion spike. No linux/mac degradation beyond what item 18 already documents below
      (window parking is out of scope for both): the warmup steps that ARE ported here (backend
      init, tonemap/encode, OverlayWindow construction) are all portable Avalonia/Core code and
      run on every OS; only the WgcCapturer.Prewarm and TrimCachedDeviceMemory calls are
      Windows-only, and both degrade to a no-op via `#if WINDOWS` rather than failing. Build +
      full solution test suite green (974 tests: 419 WPF + 358 Core + 188 App + 9
      Platform.Windows - no new tests added: CaptureGate/IdleMemoryTrimmer/TrayApp warmup
      mirror the WPF reference's own CaptureGate/IdleMemoryTrimmer/TrayApp, none of which have
      dedicated tests either - these mutate real GC/OS/window state rather than exposing
      pure testable logic).
- [x] 18-flash-dim-windows: Windows-only instant-dim flash dimmer landed (see note below for the
      overlay window pool's own status); ROESNIP_NO_FLASH fallback, measured latency before/after;
      Linux/macOS keep the direct path. (XL)
      New RoeSnip.App/Overlay/FlashDimmer.cs (Windows-only, ported near-verbatim from the WPF
      reference's src/RoeSnip/Overlay/FlashDimmer.cs) - one Avalonia window per monitor, "park
      don't hide": Show()n exactly ONCE at warmup and then permanently parked off-screen
      (x = 60000), the hot path is a single raw Win32 SetWindowPos moving the already-composited
      surface on/off its monitor (no Avalonia Show()/Hide() on the hot path). WS_EX_TOOLWINDOW +
      WindowCaptureExclusion.Apply (item 02) so the flash never bakes into a capture; a background-
      thread raw SetForegroundWindow (epoch-guarded via InvalidateForegroundClaim, same race fix
      as the WPF reference) claims focus without blocking the UI thread's capture+tonemap stretch.
      Two pure helpers moved to Core for unit testing (RoeSnip.Core/Overlay/
      MonitorPresentationOrder.cs: SetsMatch order-independent monitor-set compare,
      OrderCursorMonitorFirst cursor-monitor-first reordering) - 13 new
      MonitorPresentationOrderTests. TrayApp.TriggerCapture calls OverlayController.
      MarkTriggerTimestamp then TryShowFlash BEFORE RunCaptureFlowAsync (mirrors WPF TrayApp.cs:
      253-307); OverlayController gained the WPF's flash API (TryShowFlash/ReleaseFlash/
      OnFlashEscape/PrewarmFlash, ref-counted s_flashUsers, s_responseStartTimestamp) plus a
      per-monitor OnOverlayShown hook in OverlaySession.RunAsync's show loop that hides that
      monitor's flash (deferred to DispatcherPriority.Background, same anti-bright-rebound timing
      as the WPF reference) and logs first-overlay-visible/all-overlays-visible - Avalonia has no
      ContentRendered event, so this fires from Show() returning rather than a real paint-complete
      signal (a documented approximation, not exercised further given no observed flicker in
      testing). TryShowFlash/PrewarmFlash/FlashDimmer's own public entry points all check
      OperatingSystem.IsWindows() and ROESNIP_NO_FLASH=1 internally and no-op otherwise, so every
      call site (TrayApp, OverlayController.Finish) is unconditional and portable - this is what
      makes the OS gate double as the PERMANENT Linux/macOS behavior (direct capture-then-show,
      no parking - Wayland forbids a client positioning its own window at all, so off-screen
      parking could not exist there even in principle). StartWarmup now also pre-creates the flash
      windows on the UI thread (WarmupFlashWindows) and seeds a cached monitor list
      (s_cachedMonitors) TriggerCapture's flash reads instead of re-enumerating on the hot path,
      refreshed in the background after every capture flow (RefreshMonitorCacheInBackground) - no
      SystemEvents.DisplaySettingsChanged hook (WPF has one; Microsoft.Win32.SystemEvents is not
      referenced here and is Windows-only) - a monitor-set change is instead picked up lazily by
      FlashDimmer's own set-comparison on the next trigger's cold-build path, one trigger slower
      than the WPF reference but still correct.
      SCOPE REDUCTION (explicitly sanctioned by this item's own instructions - "if the pool
      destabilizes anything, land the flash dimmer alone first and the pool as a follow-up
      commit"): the WPF reference's OverlayWindowPool (pre-built, pre-rendered, single-use overlay
      windows claimed instead of cold OverlayWindow construction) was NOT ported this pass - every
      real OverlayWindow in this port is still constructed on-demand inside RunCaptureFlowAsync/
      OverlayController.RunAsync, same as before this item. The flash dimmer alone already
      delivers the item's core promise (instant visual feedback within a few ms of the hotkey);
      the pool is tracked as follow-up work, not silently dropped.
      MEASURED on this machine (3 monitors, NVIDIA RTX 5070 Ti, the DD-black-frame/WGC-fallback
      quirk documented in memory) via the --auto automation pipe (trigger/escape), stderr timing
      lines, comparing this commit's build against a git-stashed pre-commit build of the identical
      trigger sequence:
        BEFORE (no flash - baseline): no visual feedback at all until the overlay itself painted;
          capture-to-overlay (hotkey to the first pixel the user sees) 45 ms cold, 35-37 ms steady
          state - i.e. the user saw NOTHING for 35-45 ms after every press.
        AFTER (this commit): hotkey-to-dim 6 ms on the very first trigger, 4 ms steady state (the
          promised "instant" feedback - a 92% reduction from "nothing for 35-45 ms" to "dim in
          4-6 ms"); the overlay's own construction is unchanged (not pooled this pass) at
          capture-to-overlay 66 ms cold / 50-55 ms steady state, first-overlay-visible 123 ms cold
          / 94-99 ms steady state, all-overlays-visible 141 ms cold / 110-116 ms steady state - the
          dim covers that entire remaining stretch instead of leaving it blank.
      Verified visually: an automation `confirm save` mid-selection produced a PNG with real,
      sharp desktop content (no dim/gray wash, no overlay chrome) - the flash and overlay windows'
      capture exclusion holds. No resident process was left running afterward (test residents were
      started and stopped by the verifying session only). Full solution build + test green (987
      tests: 419 WPF + 371 Core (13 new) + 188 App + 9 Platform.Windows).
- [x] 19-recording-seams: Core encoder/audio abstractions (IVideoEncoder,
      IAudioCaptureDevice, RecordingCapabilities) with Platform.Windows Media Foundation MP4
      and WASAPI implementations; non-Windows reports MP4/audio unsupported. (L)
      Landed src/RoeSnip.Core/Recording/{IVideoEncoder,IAudioCaptureDevice,RecordingCapabilities,
      GifVideoEncoder}.cs: IVideoEncoder/IAudioCaptureDevice mirror the ICaptureBackend seam shape
      exactly (WriteFrame/WriteAudioSamples/FinishAsync; TryDequeue/Stop), each with its own
      Windows-registrant [ModuleInitializer] registry (Mp4VideoEncoderRegistry,
      AudioCaptureDeviceRegistry) plus RecordingCapabilitiesRegistry (SupportsMp4/Microphone/
      Loopback, defaults to RecordingCapabilities.None when nothing is registered - never throws).
      GifVideoEncoder wraps Core's own GifEncoder (item 04) directly, no platform dependency;
      its inner encoder is opened on a 10,000,000-ticks/sec (100ns) clock specifically so
      IVideoEncoder's single timestamp domain (MP4's native 100ns unit) needs no per-format
      conversion at any call site - item 20 converts once, like the WPF app's own MP4 branch
      already does, rather than juggling two domains. src/RoeSnip.Platform.Windows/{Mp4Encoder,
      AudioCapture}.cs are near-verbatim ports of the WPF reference (Mp4Encoder.cs,
      AudioCapture.cs) onto RoeSnip.Core.Imaging.SdrImage instead of the WPF app's own richer
      SdrImage type; both register their capability/factory via ModuleInitializer, mirroring
      WindowsCaptureBackend.cs. Linux/macOS: no implementations landed (intentional, per the
      item spec) - RecordingCapabilitiesRegistry falls through to None there, so recording will
      degrade to GIF-only/no-audio once item 20 wires RecordingController onto these seams; no
      PipeWire/CoreAudio/ffmpeg scaffolding was added speculatively. New tests: GifVideoEncoder
      exercised entirely through IVideoEncoder (dedupe-return-value, no-op audio, valid-GIF-file
      output) plus RecordingCapabilitiesRegistry select/skip mechanics (RoeSnip.Core.Tests), and
      a Windows registration + MP4 orientation-regression re-port (RoeSnip.Platform.Windows.Tests).
      Whole-solution suite green: 419 WPF + 379 Core (+8) + 188 App + 14 Platform.Windows (+5).
- [x] 20-recording-engine: RegionRecorder/RecordingController port: schedule throttle,
      patch-behind delta, pause clock, RawFramesEqual dedupe, LOH-avoidance buffer reuse,
      ROESNIP_RECORD_AUTOSAVE hook, Windows staging-ring readback behind Platform. (XL)
      Landed a new Core seam (RoeSnip.Core.Recording.IRegionCaptureSource/RegionCaptureFrame/
      RegionCaptureSourceRegistry - same [ModuleInitializer] registration pattern as
      CaptureBackendRegistry/Mp4VideoEncoderRegistry/AudioCaptureDeviceRegistry) so RoeSnip.App's
      own RegionRecorder.cs (App/Recording, new) stays a thin, fully portable wrapper with NO
      `#if WINDOWS` of its own even though the App project multi-targets a plain net8.0 TFM that
      cannot reference Platform.Windows at all: RoeSnip.Platform.Windows/WindowsRegionCaptureSource.cs
      (new) is a near-verbatim port of the WPF app's RegionRecorder onto that interface - the same
      3-slot D3D11 staging ring (StagingRingSize=3, copies into slot N while mapping slot N-1, so
      Map never blocks on a copy the GPU is still finishing), the same schedule-based throttle
      (advance a due-time by the interval per accepted frame rather than gating on since-last-
      forward, so a 50fps target against a 60Hz WGC source doesn't alias to 30fps), and the same
      WgcCapturer.CreateResources-owned private device (never WgcCapturer's own ephemeral per-shot
      cache). Non-Windows gets RoeSnip.Core.Recording.PolledRegionCaptureSource (new, portable): a
      background thread polling ICaptureBackend.CaptureAll at the SAME RecordingSchedule cadence and
      cropping in managed code - correct, but pays a full one-shot capture round trip per accepted
      frame instead of a persistent GPU session (documented accepted limitation below, not a
      functional gap - both share the identical throttle math via a new pure
      RoeSnip.Core.Recording.RecordingSchedule struct, unit-tested directly).
      RoeSnip.App/Recording/RecordingController.cs (new) ports the WPF app's RecordingController/
      RecordingSession orchestration for the single-monitor case (spanning/multi-monitor recording
      is a separate, not-yet-ported track, same as the WPF app's own project history and item 09's
      precedent note): the Setup/Capturing/Reviewing three-phase state machine, BeginCapture wiring
      RegionRecorder to whichever RoeSnip.Core.Recording.IVideoEncoder item 19 registered
      (GifVideoEncoder everywhere, Mp4VideoEncoderRegistry.Create where supported) plus
      AudioCaptureDeviceRegistry.TryStart for MP4's optional mic/system-audio track, the encoder
      thread's EncoderLoop (schedule-throttled frames off RegionRecorder.Frames, RawFrameEquality.
      RawFramesEqual pre-tonemap dedupe, GIF's patch-behind delta delay via GifEncoder.AddFrame's own
      timestamped overload unchanged from item 04, DrainAudio's pause-aware audio timestamp mapping),
      and the single accumulating _paused/_pausedTicks/_pauseStartTicks clock (Pause/Resume AND
      StopCaptureToReview's own soft-stop-into-review bookkeeping all fold into this ONE accumulator,
      ported verbatim from the WPF reference's ~1344 area - frames drop pre-readback during a pause
      because IRegionCaptureSource.Paused gates BEFORE any GPU/backend work, so the encoder thread
      only ever needs to correct for the GAP a pause leaves in later timestamps, never anything
      captured during it). LOH-avoidance buffer reuse: SdrImage.FromCapturedFrame gained a
      reuseOutput byte[] overload (extending item 10's ToneMapper.MapToSdr reuseOutput param, which
      only covered the Fp16 tone-mapped branch, to the Bgra8Srgb passthrough branch too - a recording
      can target an SDR-only monitor), and EncoderLoop alternates two persistent canvas-sized target
      buffers (gifTonemapA/B) across frames at up to 50fps, exactly mirroring the WPF reference's own
      discipline. ROESNIP_RECORD_AUTOSAVE: RecordingSession.Save's own SaveOutput honors the env var
      exactly like the WPF reference's SaveOutput (:1752-1761) - this port has no native save-file
      dialog yet (that arrives with item 21's chrome), so a caller with neither an explicit path nor
      the env var gets a clean null result instead of a dialog, documented on Save's own doc comment.
      RoeSnip.Core.Settings.RoeSnipSettings gained RecordMicrophone/RecordSystemAudio/GifSizePreset/
      Mp4SizePreset/GifFps/Mp4Fps, ported verbatim (same defaults, same fail-safe-at-use-time Parse/
      ClampFps conventions, same Max/High/Medium/Low/Min label persistence under the old enum member
      names) from the WPF app's own RoeSnipSettings fields.
      "Temporary internal start/stop hook for testing" (this item's own brief, chrome is item 21):
      RoeSnip.App/Recording/RecordingSmokeTest.cs (new) is a hidden `--record-smoketest gif|mp4
      [seconds]` CLI verb (dispatched in Program.Main after platform-hook registration, undocumented,
      not in CliOptions/PrintUsage) that drives RecordingController.StartNew -> BeginCapture ->
      StopCaptureToReview -> Save end to end against a real monitor with no chrome UI at all - the
      file's own doc comment marks it for deletion once item 21's real chrome + automation commands
      supersede it. RecordingController/RecordingSession/RoundDownToEven are public (this codebase's
      "testable slice becomes public, not an InternalsVisibleTo edit" convention) so item 21 can call
      them directly with no shape change.
      New tests: RecordingScheduleTests, RawFrameEqualityTests, GifRegionDownsampleTests (extracted
      pure math: ScaledCanvasDimension/BoxDownsample, the Compact/Minimal GIF downscale levers),
      PolledRegionCaptureSourceTests (crop-correctness/pause/origin-clamp/fault-propagation/
      channel-completion against a fake ICaptureBackend, no real capture involved) in
      RoeSnip.Core.Tests; RegionCaptureSourceRegistrationTests in RoeSnip.Platform.Windows.Tests
      (mirrors BackendRegistrationTests/RecordingSeamsRegistrationTests - proves the
      [ModuleInitializer] actually ran and Create() returns a genuine WindowsRegionCaptureSource
      against a REAL enumerated monitor, since unlike CaptureBackendRegistry's cheap wrapper
      construction this constructor eagerly builds a real D3D11 device); RecordingControllerTests
      (RoundDownToEven's H.264-parity even-floor/normalize/minimum-2px cases) in RoeSnip.App.Tests;
      SettingsTests' whole-record round-trip extended to cover all six new fields. Build + full
      solution test suite green (1026 tests: 419 WPF + 400 Core (+21) + 192 App (+4) + 15
      Platform.Windows (+1)).
      LIVE-VERIFIED on Windows exactly as this item's own brief asked: built the real win-x64
      exe and ran `RoeSnip.exe --record-smoketest gif 4` / `mp4 4` against a real 400x300 region of
      this machine's primary monitor with ROESNIP_RECORD_AUTOSAVE pointed at a temp dir, moving the
      mouse cursor around the recorded region throughout each take (cursor capture is on, so this
      produces genuine per-frame pixel motion) - the GIF take produced an 80-frame animated GIF
      decoded back with System.Drawing.Image.GetFrameCount (a real GIF decoder, not this codebase's
      own), confirming the schedule throttle/patch-behind delay/dedupe pipeline round-trips
      correctly; the MP4 take produced a valid ISO-BMFF file (ftyp/moov/mdat/avc1 boxes present) that
      Vortice.MediaFoundation's real SourceReader decoded back 109 real video samples from (a
      throwaway decode-check test, run once against the live smoketest output then deleted - not
      part of the committed suite, since the encoder's own committed Mp4EncoderTests already
      MF-decode files from this identical Mp4Encoder class on every test run). A static (no cursor
      movement)
      control take confirmed the OTHER end of the same dedupe pipeline: a mostly-unchanging region
      correctly collapsed to a single emitted GIF frame instead of paying tone-map/encode cost for
      50 identical ones. No RoeSnip process was left running afterward (each smoketest run is a
      one-shot CLI process with no tray/pipe/hotkey/mutex surface - it never touches the user's
      resident WPF or Avalonia instances, and none were running before or after).
      Deliberate scope reductions from a literal WPF port, all documented on the relevant class's own
      doc comment: (1) spanning/multi-monitor recording is NOT ported here - single-RegionRecorder
      takes only, matching item 09's own precedent that spanning recording is a separate work track
      (ported since: item 44);
      (2) the Windows ring's raw readback buffers are plain `new byte[]`, not an ArrayPool rental -
      Core's CapturedFrame has no pooled-buffer-return-on-Dispose contract anywhere in this port
      (WgcCapturer's own one-shot Capture() already follows the same plain-allocation convention), so
      the LOH-avoidance requirement is satisfied where it actually matters at recording cadence - the
      tone-mapped SdrImage output buffer reuse in RecordingController's own encoder loop - rather than
      at the raw-capture layer; (3) no chrome/outline UI, display-change safety net, or CaptureGate
      integration - all explicitly item 21's job per this item's own brief ("no user-facing UI in
      this item beyond a temporary internal start/stop hook").
      Non-Windows (linux/mac net8.0 TFM): builds cleanly (verified via `dotnet build -f net8.0`, no
      RID) - RecordingController/RecordingSession/RegionRecorder/RecordingSmokeTest are all portable
      code with zero Platform.Windows reference, and RegionCaptureSourceRegistry.Create falls back to
      PolledRegionCaptureSource automatically. Recording itself degrades exactly as item 19 already
      documented and this item's own PolledRegionCaptureSource doc comment repeats: GIF-only (no MP4/
      audio candidates registered on those OSes), correct output but a plain per-frame capture round
      trip instead of the Windows ring's persistent low-latency GPU session - cannot be measured live
      without Linux/macOS hardware, tracked as an accepted limitation below, not silently glossed
      over.
- [x] 21-recording-chrome: 3-state RecordingChrome UI, RegionOutline click-through,
      PrtScr stop-and-save state machine, recording Share integration (temp file kept on
      failed upload), automation record/preset/fps/chrome commands. (XL)
      RecordingChrome.cs (new, code-built like the WPF reference and this port's own FlashDimmer -
      no .axaml) ports the Setup/Recording/Reviewing state machine, Start/Stop toggle, Pause/Resume,
      inline Restart confirm swap, mic/system-audio toggles (disabled + captioned, never hidden, when
      RoeSnip.Core.Recording.RecordingCapabilitiesRegistry reports them unsupported), the Quality/FPS
      rows with a live RecordingSizeEstimator readout, and Save/Share gating (SetShareAvailable, a
      fresh per-Reviewing-entry check) verbatim from the WPF reference. DELIBERATE simplification:
      buttons/toggles are plain Avalonia Button/ToggleButton with literal Background/Foreground colors
      instead of the WPF reference's hand-built ControlTemplate+Trigger recipe - Avalonia's Fluent
      theme supplies hover/press chrome, so the exact hover recipe is lost but the at-rest on/off
      legibility (solid orange = on, dim ghost = off) the WPF doc comment calls out as the important
      part is kept. Positioning uses Avalonia's own Position(PixelPoint)/Width/Height(DIP) the same
      way OverlayWindow already does, not FlashDimmer's latency-critical raw SetWindowPos (this window
      repositions only on a drag/state change, an ordinary case Avalonia's window API already handles
      correctly - ROESNIP_DIAG_NOEXCLUDE/WDA_EXCLUDEFROMCAPTURE reused verbatim via item 02's own
      WindowCaptureExclusion.Apply, called from Opened).
      RegionOutline.cs (new) is a genuine MECHANISM deviation from the WPF reference, documented on
      the class's own doc comment: WPF achieves cross-process click-through via a real alpha-0
      WS_EX_LAYERED pixel plus a subclassed WM_NCHITTEST; this port has no safe way to subclass
      Avalonia's own Win32 window procedure, so it instead toggles the WS_EX_TRANSPARENT extended
      style bit on/off via a 16ms poll (GetCursorPos + GetAsyncKeyState(VK_LBUTTON/SHIFT/CONTROL), no
      window-message hook at all) - band/modifier-held-inner/active-drag clears WS_EX_TRANSPARENT
      (this window receives ordinary Avalonia pointer input there), a plain click-through inner sets
      it (real OS-level cross-process click-through, the same well-established Win32 mechanism many
      overlay apps use). Functionally equivalent contract (interior click-through, band/handles
      hit-testable, Setup=resize/Capturing+Reviewing=move-only), same ZoneAt/ApplyDrag math ported
      verbatim, same even-dimension/min-size/single-clamp rules - just no genuine per-pixel alpha
      semantics to replicate. Windows and Linux (X11/XWayland: override-redirect window whose X
      input shape is the band, band drags via pointer events; no Shift/Ctrl move from inside).
      macOS recordings have no region boundary marker or drag UI (accepted limitation).
      RecordingController.cs (item 20's file) gained PhaseChanged/PausedChanged/Ended events, a
      public RecordingSessionPhase mirror of the private Phase enum, Monitor/SelectionPx/Format/
      Elapsed properties, Restart() (WPF's RestartTake - hard-stop, discard, back to Setup WITHOUT
      tearing the session down) and BeginShareHandoff()/RecordingShareHandoff (hard-stop + rearm,
      returns the temp path/format/filename/content-type for the caller's own upload - mirrors
      RequestShare's hard-stop-then-rearm half exactly, with provider resolution/upload left to the
      new orchestration layer, which has no reference to Sharing/ShareManager itself). New
      Recording/RecordingOrchestrator.cs owns the whole UI layer of one recording: builds
      RecordingChrome + (Windows-only) RegionOutline, wires chrome events to session methods and
      session PhaseChanged/PausedChanged/Ended back onto chrome/outline, runs the 250ms elapsed-time
      ticker, and implements RequestShare VERBATIM against the WPF reference's 422e87a contract -
      resolve the provider from a FRESH SettingsStore.Load() and check it BEFORE the session's
      irreversible hard-stop (a no-op with the take untouched if nothing resolves), temp file deleted
      ONLY on a successful upload, kept with its full path named in the error balloon on failure, the
      Share gate re-checked every time Reviewing is (re-)entered. Live-verified this exact contract
      (see the recording section of docs/testing.md): `chrome share` with no provider configured left a
      Reviewing take completely untouched and logged the exact expected message.
      PrtScr state machine (item 21d): TrayApp.TriggerCapture now checks
      RecordingOrchestrator.IsActive and calls RequestPrtScrAction() BEFORE MarkTriggerTimestamp/the
      flash/anything else (mirrors the WPF reference's TrayApp.cs:255-260 exactly, including the
      "not a new capture trigger" comment) - RecordingOrchestrator.AdvanceOnPrtScr maps
      Setup->BeginCapture, Capturing->StopCaptureToReview, Reviewing->Save, same as the WPF
      reference's AdvanceOnPrtScr. CaptureGate hand-off: AppComposition.RunCaptureFlowAsync no longer
      unconditionally exits CaptureGate/schedules the idle trim in its own finally - a
      RecordingRequested result skips both (handedOffToRecording), and RecordingOrchestrator.OnEnded
      is what eventually releases the gate once the WHOLE recording (however it ends) is truly over,
      mirroring the WPF reference's "CaptureGate is held by RecordingController across all three
      phases" design.
      Toolbar/overlay wiring (item 21c): ToolbarControl gained a Record button (a MenuFlyout with
      "Record MP4"/"Record GIF", left-click-opens-menu like the WPF reference's ContextMenu) between
      the Save-HDR and Share groups. OverlayController gained OverlayCommand.RecordMp4/RecordGif and
      OverlaySession.Record (packages Monitor/SelectionPx/RenderSelectionWithAnnotations onto a new
      OverlayResult.RecordingRequested field and Finish()es the overlay exactly like Copy/Save/
      SaveHdr, WITH a spanning-selection guard - "select a region on one monitor" - since spanning
      recording is a separate, not-yet-ported track per item 20's own note; lifted by item 44) plus
      RecordForAutomation.
      Program.cs's OverlayResult gained RecordingRequested (a new optional trailing field, existing
      positional constructors unaffected) and AppComposition gained the StartRecording hook, set by
      RecordingOrchestrator.Init via [ModuleInitializer] exactly like OverlayController.Init sets
      RunOverlay.
      Automation (item 21f): AutomationServer's record/preset/fps/chrome commands are now LIVE
      (HandleRecord polls for "setup" rather than treating a transient "idle" hand-off gap as settled,
      mirroring the WPF reference's own HandleRecord doc comment exactly), select routes to
      RecordingOrchestrator.SetSelectionForAutomation (monitor-relative<->virtual-desktop-absolute
      conversion, single-monitor only) when a recording is active, escape routes to
      RecordingOrchestrator's own "cancel" chrome action first, and GetStateSnapshot's recording
      branch mirrors the WPF reference's mode/format/preset/estimate/fps/fpsRange shape exactly.
      docs/testing.md's recording section replaces the old "not yet supported" stub with the full command
      reference plus a live-verified worked example.
      Tests: 5 new RecordingSessionSetupPhaseTests (tests/RoeSnip.App.Tests/RecordingControllerTests.cs)
      cover the Setup-phase guard clauses new to this item (Restart/BeginShareHandoff no-op when
      nothing has been captured yet, Elapsed==Zero at Setup, the full Setup->CancelAndDiscard->Ended
      teardown path, StartNew's already-active guard) - scoped to what's testable without a real
      capture backend/encoder, same precedent this file's own pre-existing RoundDownToEven tests set;
      BeginCapture's own real pipeline is exercised live instead (see below), matching item 20's own
      documented "mutates real GC/OS/window state" precedent for the untestable slice. Build + full
      solution test suite green (1031 tests: 419 WPF + 400 Core + 197 App (+5) + 15 Platform.Windows).
      Deliberate scope reductions, all documented on the relevant class's own doc comment: (1)
      SpanningCanvasCompositor was NOT ported - recording itself is single-monitor-only in this port
      per item 20's own scope note (spanning recording is a separate, not-yet-landed track for BOTH
      apps' history), so there is nothing for a spanning selection to composite; Record on a spanning
      selection surfaces an honest error instead of silently recording one monitor (ported since:
      item 44). (2) Save dialog: DONE
      (2026-11-23). Reviewing Save, PrtScr-in-Reviewing and the prompt's Save / Save as... open
      Avalonia's StorageProvider save picker on the chrome window (Win32 dialog, xdg FileChooser
      portal on Linux, NSSavePanel on macOS) with WPF PickSavePath's values: Settings' save folder,
      roesnip_yyyyMMdd_HHmmss.mp4|.gif, one "MP4 video (*.mp4)" / "GIF image (*.gif)" type, the
      extension added when typed without one (Recording/RecordingSaveNames.cs);
      ROESNIP_RECORD_AUTOSAVE still skips it. Save moves the temp take, Save again copies it, as in
      WPF. Deliberate deviations: the dialog opens BEFORE the hard stop, so Cancel leaves the take in
      Reviewing, still Resumable (WPF discards the take on Cancel); a failed move keeps the temp take
      and parks on the prompt with it; the chrome drops Topmost for the dialog instead of hiding.
      Automation `chrome save|saveagain` honour an optional "path" (no dialog). Unit tests:
      RecordingSaveNamesTests and the chrome-path ValidateArgs cases; the dialog itself is not
      live-verified on any OS yet. (3)
      RegionOutline is Windows-only (see above).
      LIVE-VERIFIED on Windows (this machine, standalone `--automation` instance with
      ROESNIP_RECORD_AUTOSAVE set to a scratch dir, started and killed by this item's own session,
      never the user's real resident): the full trigger->select->record gif->three PrtScr-simulating
      `trigger` presses (Setup->Capturing->Reviewing->Save-and-rearm)->preset/fps changes->cancel
      cycle end to end; the produced GIF decoded via a REAL decoder (System.Drawing.Image,
      GetFrameCount) at the exact requested 400x300 dimensions; `chrome share` with no provider
      configured left the session in Reviewing untouched (fail-closed contract verified) and logged
      the exact expected stderr message; a screenshot (includeExcluded) of a fresh MP4 Setup session
      confirmed RecordingChrome renders correctly (audio toggles, Quality row, FPS slider, live
      estimate, correct Setup-phase button enable states) anchored below RegionOutline's dotted
      boundary around the selected region. NOT verified live: RegionOutline's own band drag/resize
      (needs live mouse input, same interactive-session gap items 07/08 already carry) and MP4 mic/
      system-audio capture (item 19's own Mp4Encoder/AudioCapture tests already cover that path; this
      pass didn't re-exercise real WASAPI devices).
      No linux/mac degradation beyond what's documented above and in Accepted limitations: GIF
      recording (item 19/20's own existing degrade) works identically end-to-end including this
      item's new chrome/PrtScr/Share/automation layers, which are all portable Avalonia/Core code with
      zero OS-specific branches outside RegionOutline itself; only the region-boundary visual/drag UI
      is missing there.
- [x] 22-color-picker: Standalone eyedropper (ColorPickerWindow, format catalog, shade
      strip, recent colors, magnifier format-driven value lines, Esc-closes-picker fix). (XL)
      Landed src/RoeSnip.Core/Color/{ColorFormatting,ColorFormatTemplate,ColorNames,
      BoundedColorList,PickedColorInfo,ColorFormatEntry,ColorFormatCatalog}.cs - the WPF app's own
      Overlay/* copies (same names) ported verbatim/adapted into Core (PickedColorInfo's
      System.Windows.Point became two plain doubles, ScreenPxX/ScreenPxY - Core has no UI-framework
      point type to spend on it), WPF's own files left untouched. RoeSnipSettings.ColorFormats added
      (empty = not-migrated sentinel, same pattern as PaletteColors). Ported the three WPF test files
      (ColorFormattingTests/ColorFormatTemplateTests/BoundedColorListTests) into RoeSnip.Core.Tests
      and extended SettingsTests' round-trip coverage to ColorFormats - 770 -> 1091 tests total
      across all four suites (197 App.Tests + 15 Platform.Windows.Tests + 460 Core.Tests + 419 WPF
      Tests, all green).
      App: new src/RoeSnip.App/Overlay/ColorPickerWindow.axaml(.cs) - same layout as WPF's XAML
      (custom title bar/BeginMoveDrag, Pick/recents/gear row, swatch+shades, format rows), rebuilt
      with Avalonia idioms (a real Popup instead of WPF's, Button-based swatches instead of raw
      Border+mouse-event wiring, a nested code-built CustomFormatDialog with Enter/Escape handled
      locally since Avalonia's Button has no IsDefault/IsCancel). Both DELIBERATE behaviors called
      out in the item brief are carried: Esc closes the FormatsPopup first if open else closes the
      window WITHOUT touching OverlayController/any active session (self-contained handler, no
      shared-state reach-over - this is what caused the original WPF bug), and item 02's capture
      exclusion is applied via the same AppShell.WindowCaptureExclusion.Apply(this) every other
      Avalonia window in this app uses.
      OverlayWindow: added the pick-only-mode field/callback (_pickOnlyMode/_onColorPicked) and
      TriggerColorPick, threaded through OverlaySession/OverlayController the same way WPF does
      (onColorPicked wired into EVERY session, not just pick-only ones, since a plain click on an
      ordinary session's overlay also triggers a pick when ColorPickerEnabled). This RETIRES the
      Avalonia port's old click-to-inspect color-info panel (ShowColorInfo/DismissColorInfo, and the
      Esc two-stage dismiss-panel-first logic) entirely - that panel was itself the pre-round-2 WPF
      behavior the frozen WPF app has since fully replaced with this same standalone-window flow, so
      removing it is a straight parity fix, not a feature cut. OverlayController gained
      OnColorPicked (singleton window management) and TriggerPickModeCapture/RunPickModeCaptureAsync
      (the "Pick" button's re-capture flow), sharing AppShell.CaptureGate with the normal hotkey/
      tray/pipe flow exactly like the WPF app's OverlayController/RecordingController do.
      Magnifier: replaced the old hard-coded hex/RGB/nits triplet with the ordered, ColorFormats-
      driven value lines (ActiveFormats = enabled+InLoupe subset), finishing item 06's own deferral
      note ("a future standalone eyedropper window, item 22").
      Screenshot-verified via a throwaway off-repo harness (a minimal standalone Avalonia
      Application, never RoeSnip.App's own App/TrayApp - no single-instance/hotkey machinery
      touched, no resident process involved): showed ColorPickerWindow briefly with
      ROESNIP_DIAG_NOEXCLUDE=1 (the same escape hatch WindowCaptureExclusion documents for exactly
      this), GDI-screenshotted the default view and the gear popover, confirmed swatch/shades/
      format-rows/recent-colors/popover reorder controls all render correctly, then closed the
      window and exited. One real mistake caught and fixed during this pass: the harness initially
      called the real (internal, via reflection) ApplyPick, which persists RecentPickedColors via
      SettingsStore.Save - writing to this dev machine's actual RoeSnip.App settings.json. Caught
      from the screenshot review, the harness was changed to set the private display fields directly
      (no persistence path), and the one stray entry it had written was reverted by hand before
      moving on.
      No platform limitation: the whole subsystem (Core catalog/template engine, ColorPickerWindow,
      Magnifier's format lines, pick-only overlay mode) is portable Avalonia/Core code with zero
      OS-specific branches outside the already-existing WindowCaptureExclusion seam (which already
      degrades to a documented no-op on Linux/macOS per item 02).

- [x] 23-settings-redesign: Settings/ShareProvidersWindow/ShareProviderEditWindow re-skinned onto
      the shared Rl* token contract in both apps, fixing the reported white/gray-on-white
      illegibility (dropdowns especially) and reorganizing SettingsWindow into scannable groups.
      WPF root cause: the three settings windows styled controls with plain property setters only
      (Background/Foreground/BorderBrush) on TargetType-only styles, which WPF's default Aero2
      templates mostly ignore - the ComboBox toggle and its Popup drew system-light chrome
      regardless, Button hover/pressed flipped to a light system gradient, CheckBox stayed light.
      WPF gained src/RoeSnip/Theme/RoeSnipTheme.xaml (a plain ResourceDictionary merged into each
      window's Window.Resources, since this app has no App.xaml/application-scope merge point):
      full ControlTemplate retemplates for ComboBox/Button/CheckBox/TextBox/PasswordBox/ScrollBar/
      ToolTip modeled on the already-shipped Overlay/ToolbarControl.xaml dark templates, plus
      SectionCardStyle/SectionHeaderStyle/ExpanderHeaderToggleStyle (WPF has no native Expander)
      and the legacy PanelBrush/BorderBrush2/AccentBrush/MutedBrush/WarnBrush/OkBrush/ErrorBrush
      alias keys the provider windows' code-behind looks up via Resources["..."], repointed at
      real Rl* tokens (retiring two invented one-off accent colors: WarnBrush's orange and
      OkBrush's blue) so no .cs lookup needed to change.
      Avalonia side: the FluentTheme Dark base already renders every stock control legibly (no
      white-on-white bug there) - the two real gaps were (1) the accent axis being unconfigured,
      so accent-driven states rendered in the OS/platform accent color instead of brand orange,
      and (2) ShareProvidersWindow/ShareProviderEditWindow having zero window-level styling plus
      three hardcoded off-token literal colors (#FF9A9A9A/#FFDC6B2E/#FFFF6B6B). Fixed in
      App.axaml: seven SystemAccentColor* Color overrides (Light1/Dark1 reuse
      RlPrimaryGoldLight/RlGoldBorderSolid exactly; Light2/Light3/Dark2/Dark3 are the only new
      literal hex this pass introduces, stepped along the same #FF6B35 ramp, invisible on their
      own); the four Style Selector="TextBox|ComboBox|CheckBox|Button" blocks and the Button.accent
      class promoted from SettingsWindow.axaml's own Window.Styles to Application.Styles, plus a
      new Style Selector="Window" (Background/Foreground/FontFamily/FontSize) that fixes both
      other windows' missing styling as a free side effect - including the ad-hoc Yes/No
      confirmation Window ShareProviderEditWindow builds inline in code; a Button.danger:pointerover
      style (forces pure white text on the red fill, matching WPF's AUDIT CORRECTION: RlTextPrimary
      on RlDangerHoverBrush measures 4.13:1, failing the >=4.5:1 body-text bar white measures
      4.83:1); an Expander ControlTheme override (transparent background, RlTextPrimaryBrush
      foreground); and Border.card/TextBlock.section-header classes mirroring WPF's
      SectionCardStyle/SectionHeaderStyle. No ComboBox/CheckBox retemplate needed on this side -
      confirmed empirically after the accent override that popups/checked states render orange,
      not platform blue. ShareProvidersWindow.axaml.cs/ShareProviderEditWindow.axaml.cs's static
      brush fields now resolve via Application.Current.Resources instead of independently-typed
      hex (same OkBrush-blue/WarnBrush-orange retirement as the WPF alias repoint); RemoveButton
      gained Classes="danger".
      SettingsWindow (both apps) regrouped into Capture/Behavior/Startup/Updates/Sharing cards
      inside a scrollable region with a pinned Save/Cancel footer bar (the WINDOW is clamped to the
      screen's working area - SystemParameters.WorkArea on WPF, Screens.ScreenFromWindow on
      Avalonia - so the content decides the height and the ScrollViewer only engages on a screen
      too short to show it all; the first cut used a fixed MaxHeight=640 on the ScrollViewer, which
      hid the whole Sharing section below the fold on a 1440p desktop with room to spare and cut
      the Startup card mid-line), a collapsed-by-default Advanced disclosure (native Expander on
      Avalonia; hand-rolled ToggleButton on WPF, which has none), unified window width (480, was
      420 WPF / 440 Avalonia), unified checkbox copy ("Start RoeSnip at login" on both apps,
      was two different sentences), shortened AutoSaveHdrCheckBox copy ("Save HDR copy" + a new
      caption replacing the old crammed-in full-sentence label) and ElevationStatusText copy
      ("Currently: running as administrator|not elevated", was a longer "Currently running as
      administrator: yes/no" line). No `x:Name` was renamed and no setting/behavior changed in
      either app - this is a presentation-only pass, same field set, same validation, same save
      semantics. Every `x:Name` referenced by both apps' code-behind still exists under its
      original name.
      Two more fixes came out of driving the built apps and looking at the result (via the new
      `settings` automation command below, then screenshotting): WPF's three system-chromed windows
      wore a bright white caption bar over a pure-black window, because the non-client area belongs
      to DWM and no Style can reach it - App/DarkTitleBar.cs now sets
      DWMWA_USE_IMMERSIVE_DARK_MODE on SourceInitialized for all three (Avalonia already gets a
      dark caption from its Dark theme variant, so this closes the gap rather than opening one);
      and WPF's ComboBox template let a long selected-item label run underneath the dropdown arrow
      (the arrow now has its own reserved 20px column and the content presenter is clipped to
      its own), with the provider editor's Upload kind item labels shortened to "Multipart form" /
      "Raw file bytes" in BOTH apps since they sit in a half-width column.
      One WPF-only fold-in from the settings spec's section 2.3 exception: RestartElevatedButton
      (Avalonia-only - WPF has no equivalent, only its one-shot post-enable restart prompt) now
      also sets `IsVisible` (previously only `IsEnabled` toggled), so it stops occupying layout as
      a dead-looking always-visible control when there's nothing to restart into.
      Parity gaps, both deliberate and unavoidable, not silently dropped: (1) WPF must duplicate
      Background/Foreground/FontFamily/FontSize on every window (SettingsWindow.xaml,
      ShareProvidersWindow.xaml, ShareProviderEditWindow.xaml) since it has no App.xaml/
      application-scope resource merge point; Avalonia centralizes the identical values in one
      App.axaml "Window" style selector - same visual result, different mechanism, impossible to
      unify further without giving the WPF app an App.xaml (out of scope for a styling pass).
      (2) WPF's ComboBox/Button/CheckBox/TextBox/PasswordBox/ScrollBar/ToolTip needed full
      ControlTemplate retemplates because Aero2's default templates draw system-light chrome
      regardless of property setters; Avalonia's FluentTheme Dark templates were already correct,
      so the equivalent Avalonia work is three narrow fixes (accent color, promoted plain-property
      styles, two windows' missing root styling) - not a retemplate. This is a real architectural
      difference between the two toolkits' theming models, not an inconsistency introduced by this
      pass. (3) Explicitly out of scope on both apps (tracked as follow-ups, not silently
      dropped): Escape during hotkey capture committed Escape as the new hotkey (fixed in both
      apps in item 40: Escape cancels); Avalonia
      still has no window `Icon` set on any of the three windows (WPF sets one on all three) - a
      real taskbar/alt-tab parity gap, unrelated to color/contrast, not touched here.
- [x] 24-settings-legibility-audit: Exhaustive follow-up legibility audit across every user-visible
      surface in both apps (not just the three settings windows item 23 touched), triggered by a
      report that the item-23 pass still missed things. Found and fixed:
      - WPF SettingsWindow.xaml.cs/ShareProviderEditWindow.xaml.cs/ShareProvidersWindow.xaml.cs:
        every System.Windows.MessageBox.Show call (10 in SettingsWindow, 2 in
        ShareProviderEditWindow, 2 in ShareProvidersWindow - the exact gap item 23's own tail note
        flagged as deferred) replaced with a new owned modal, src/RoeSnip/App/OwnedMessageWindow.cs
        (ShowOk/ShowYesNo, synchronous like WPF's Window.ShowDialog always is), mirroring the
        Avalonia app's own pre-existing owned-dialog precedent (AppShell/TrayApp.cs and
        AppShell/ShareProviderEditWindow.axaml.cs's ShowYesNoDialogAsync) - merges
        Theme/RoeSnipTheme.xaml itself (same per-window pattern every other WPF window uses) and
        calls DarkTitleBar.Apply, so it gets the exact same dark chrome/caption as every other
        window instead of system-light MessageBox chrome. No behavior change - same message text,
        same OK/Yes-No semantics, same modal-blocks-input contract. TrayApp.cs's own MessageBox
        calls (About, update-check dialogs, PrintScreen consent) were deliberately NOT touched -
        that file is the hotkey/capture-trigger path a concurrent session owns this same session,
        out of this pass's territory; they remain the one MessageBox usage left in the WPF app,
        tracked as a further follow-up.
      - src/RoeSnip/Overlay/ColorPickerWindow.xaml.cs's CustomFormatDialog (the ad-hoc
        WindowStyle.ToolWindow "Add/Edit custom color format" dialog) never called
        DarkTitleBar.Apply - a real DWM caption bar, missed because this dialog predates
        DarkTitleBar.cs and lives outside the three windows item 23 enumerated. Fixed (one call,
        same recipe as the other three call sites). Its Avalonia twin
        (RoeSnip.App/Overlay/ColorPickerWindow.axaml.cs's own CustomFormatDialog) already sidesteps
        this entirely via WindowDecorations.BorderOnly (no caption drawn at all) - no port needed,
        Avalonia's approach is simply immune to this class of bug.
      - src/RoeSnip/Overlay/ColorPickerWindow.xaml had two ToolTip="..." strings (PickButton,
        GearButton) with nothing to style them - this window has no App.xaml/merged dictionary
        reachable and never defined its own ToolTip style, so both rendered WPF's default Aero2
        system-light tooltip. Fixed with a local Window.Resources ToolTip style using this window's
        own established plain-literal-hex convention (no Rl* tokens - matches its header comment).
      - src/RoeSnip/Overlay/ToolbarControl.xaml (the pre-existing "reference" dark overlay toolbar,
        untouched by item 23 by design) was missing TWO implicit styles entirely: ScrollBar (its
        DarkComboBoxStyle/DarkEditableComboBoxStyle Popups wrap ItemsPresenter in a plain
        ScrollViewer with no ScrollBar override - invisible for the small size-preset dropdown but
        a real, visible default light Aero2 scrollbar for FontFamilyComboBox, which lists every
        installed system font and reliably overflows MaxHeight="260") and ToolTip (~15 ToolTip="..."
        attributes across every tool/action button plus SizeComboBox and SaveHdrMenuItem, all
        rendering default Aero2 system-light tooltips over this fully dark, always-on-top overlay).
        Both fixed by duplicating RoeSnipTheme.xaml's own ScrollBar/ToolTip recipes directly into
        this file's UserControl.Resources using its own already-declared 17 base tokens - a
        deliberate duplication, not a repoint, per this file's own standing "don't churn a working,
        load-bearing overlay control to deduplicate tokens" rule. Avalonia's ToolbarControl.axaml
        needs no equivalent fix - FluentTheme Dark's own ComboBox popup and ToolTip control themes
        are already dark (the same empirically-confirmed "no retemplate needed" finding item 23
        made for ComboBox/CheckBox extends to ScrollBar/ToolTip here).
      - RoeSnip.App/Overlay/ColorReplaceFlyout.cs's ten quick-pick swatch buttons used
        `BorderBrush = Brushes.Gray` (a flat #808080, off-palette - the one genuinely new,
        unauthorized gray this audit found). Fixed to a literal ARGB(0x24,0xFF,0xFF,0xFF) field
        matching RlBorderStrongBrush/ToolbarControl.axaml's own ".swatch" rest-state border exactly,
        so the flyout's swatches read as the same product as the toolbar's own persisted palette
        row instead of a slightly-off imitation.
      - A real WCAG contrast bug, present in BOTH apps: RlDangerHoverBrush (#DC2626) was being used
        as TEXT color directly on a dark surface in four places - Avalonia's SettingsWindow.axaml
        (WaylandHotkeyCaption, ValidationErrorText) and ShareProviderEditWindow.axaml
        (ValidationErrorText, plus the ErrorBrush field driving TestStatusText's Failed state) - and
        WPF's ShareProviderEditWindow.xaml.cs (TestStatusText's Failed state, via RoeSnipTheme.xaml's
        ErrorBrush alias). Computed properly (composited alpha over the real backdrop first, per
        this audit's own brief): RlDangerHoverBrush measures 4.35:1 as text on the window's pure-
        black background and 3.66:1 on RlBgElevated - both under the >=4.5:1 body-text bar for
        13px/12.5px text - because it had only ever been verified as a BUTTON FILL (paired with
        light text, item 23's own AUDIT CORRECTION) or a non-text border/fill (>=3:1 bar). Fixed by
        adding one new shared token to both theme files, RlDangerTextBrush (#E05A5A) - not an
        invented hue: it is the exact value src/RoeSnip/Sharing/ShareResultWindow.xaml had already
        been using locally for this exact "error text on a dark card" case the whole time (5.78:1 on
        black, 4.87:1 on RlBgElevated - both pass), promoted to a shared token instead of a one-off
        local literal, and reused for RoeSnip.App/Sharing/ShareResultWindow.axaml.cs's own
        StatusErrorBrush (previously a hardcoded #DC2626 duplicate - this was ALSO a genuine WPF/
        Avalonia color mismatch on top of the contrast failure, since WPF's own ShareResultWindow
        never had this bug). RlDangerHoverBrush itself is untouched - still used correctly for
        every button-fill/border call site (DangerButtonStyle, Button.danger:pointerover, the
        toast's error border) where >=3:1 is the right bar and it already clears it.
      - Confirmed already correct, no changes needed: WPF SettingsWindow.xaml/ShareProvidersWindow.
        xaml/ShareProviderEditWindow.xaml (item 23's own work, re-verified); their Avalonia twins;
        both apps' ShareResultWindow chrome besides the one color fixed above; Avalonia's
        Application-wide Window/TextBox/ComboBox/CheckBox/Button styles and the ad-hoc Yes/No
        Window ShareProviderEditWindow.axaml.cs builds in code (genuinely reaches the global Window
        style with zero local overrides, verified by reading the constructor); both apps' tray
        context menus (WPF's WinForms ContextMenuStrip and Avalonia's NativeMenu are both OS-owned
        shell chrome, not app-themeable - accepted like system dialogs; note Avalonia's NativeMenu
        happens to follow the OS dark-mode setting automatically on Windows 10/11 while WinForms'
        ContextMenuStrip does not, a pre-existing toolkit-level divergence, not something introduced
        or fixable here); Avalonia's TrayApp.ShowToast (already fully token-based); every system
        Open/Save/folder-picker dialog on both apps (WPF's System.Windows.Forms.FolderBrowserDialog/
        ColorDialog, Avalonia's StorageProvider pickers) and every native MessageBox still in
        TrayApp.cs (both out of this pass's territory, both accepted OS chrome); the ColorPickerWindow
        format-row popup, recent-colors swatches, and shade panel (all already token/literal-correct);
        both apps' scrollbars in the three settings windows (already covered since item 23).
        RecordingChrome/RegionOutline/FlashDimmer's own parked windows (both apps) were left
        deliberately unexamined - recording/capture-trigger chrome, explicitly outside this pass's
        assigned territory (XAML/AXAML/theme/settings-window/provider-window/dialog surfaces only).
      Build + full solution test suite green (1264 tests: 446 RoeSnip.Tests + 595 Core.Tests + 208
      App.Tests + 15 Platform.Windows.Tests - no test count change, this is a presentation-only
      pass). StaticResource/Resources[] key audit: every new or repointed key
      (RlDangerTextBrush in both RoeSnipTheme.xaml and App.axaml, AccentButtonStyle referenced from
      the new OwnedMessageWindow.cs) was grepped end-to-end for exact spelling match against its
      defining dictionary - no live-render harness exists for these windows (same "reviewed by eye"
      precedent items 12/23 already established), so this plus a green build is the available
      verification; RoeSnipTheme.xaml's own DEFINITION ORDER rule was preserved (RlDangerTextBrush
      added to section 1 alongside the other base tokens, before section 2's ErrorBrush).
- [ ] 13e-xplat-install-self-update (code landed, live update on Linux and macOS outstanding):
      install, start at login and self-update on Linux and macOS, same shape as Windows
      (AppShell/UpdateManager.cs, StartupManager.cs, LinuxDesktopIntegration.cs; path, asset,
      file-content and swap logic in Core/Updates, unit-tested in CrossPlatformInstallTests and
      UpdateManagerTests). Asset per OS + ProcessArchitecture (UpdateAssetNames):
      RoeSnipApp-win-<x64|arm64>.exe(.gz), RoeSnip-linux-<arch>.AppImage,
      RoeSnip-osx-<arch>.app.tar.gz.
      - Linux, only from an AppImage ($APPIMAGE): Install copies it to
        $XDG_DATA_HOME/RoeSnip/RoeSnip.AppImage (default ~/.local/share), writes
        applications/net.roelite.roesnip.desktop (named after the portal app id; a "Capture"
        action runs `capture`), copies $APPDIR/roesnip.png to icons/hicolor/256x256/apps, and
        $XDG_CONFIG_HOME/autostart/net.roelite.roesnip.desktop; the Downloads AppImage is deleted
        on the installed copy's next start. Update: under the per-install lock
        RoeSnip.AppImage.update.lock (every OS: one updater at a time, a second one skips or,
        for --self-update-now, waits up to 5 min), download to RoeSnip.AppImage.new-<pid>, size +
        SHA-256 check, chmod 755, rename target -> .old and .new-<pid> -> target, idle gate,
        pending marker, exec the AppImage with every inherited fd close-on-exec (the AppImage
        FUSE keepalive fd otherwise keeps the old mount daemon alive). Startup cleanup deletes
        .new / .new-* only when older than 1 h.
      - macOS, only from a .app bundle: Install copies the bundle with /usr/bin/ditto to
        ~/Applications/RoeSnip.app (the source bundle is left alone) and writes
        ~/Library/LaunchAgents/net.roelite.roesnip.plist (RunAtLoad, ProgramArguments = the
        bundle executable). Update: download the .app.tar.gz, verify, /usr/bin/tar -xzf into
        ~/Applications/.RoeSnip-update, idle gate, then rename RoeSnip.app -> RoeSnip.app.old and
        the staged bundle into place (swap after the idle gate: a folder-published app loads
        assemblies lazily from its bundle path), /usr/bin/xattr -dr com.apple.quarantine,
        relaunch with /usr/bin/open -n.
      - Crash-loop guard (UpdateHealthMarker) and .old restore run on every self-updating copy;
        replace-on-run matches a Linux AppImage process by the APPIMAGE in /proc/<pid>/environ.
        The idle gate also waits for a running recording. Settings' start-at-login toggle now
        writes the autostart entry / LaunchAgent.

## Platform limitations (accepted)

These are not work items. They are behaviors whose honest resolution on the named OS is
"document and degrade gracefully", either because the OS has no equivalent capability or
because a correct implementation needs live hardware this repo cannot exercise.

- Capture exclusion on Linux: X11/Wayland compositors expose no per-window capture-exclusion
  API, so the windows that can be up during a capture (toasts, share result, colour picker) are
  hidden first and shown again after (item 40, `AppShell/CaptureWindowHider.cs`); the recording
  chrome stays off the selection instead. macOS excludes the parent RoeSnip app in scksnap's
  SCContentFilter (item 29), from the first capture after RoeSnip has a window ScreenCaptureKit lists.
- Global hotkey on Wayland: compositors forbid global key grabs, so the XGrabKey hotkey (item 41)
  stays X11-only.
  AppShell/LinuxGlobalShortcuts.cs: GNOME gets a gsettings custom keybinding `roesnip` running
  `<exe> capture` (silent; skipped when another custom entry uses the key); other desktops use
  the GlobalShortcuts portal (shortcut id `capture`, preferred_trigger from
  LinuxShortcutFormat.ToPortalTrigger, re-bound on a hotkey change), which shows a dialog. A key
  gnome-shell still holds is never bound; a portal bind with no answer in 30 s falls back to the
  GNOME keybinding. GNOME 50 live: a BindShortcuts for bare Print never answered because
  gnome-shell's show-screenshot-ui holds it. AppShell/GnomePrintScreenTakeover.cs (no prompt,
  owner rule) clears only the conflicting org.gnome.shell.keybindings accelerator, backed up in
  GnomeShellKeybindingBackup; Settings' TakeOverSystemPrintScreen (default on) turned off
  restores it and moves the hotkey to Ctrl+PrintScreen. The one-time toast and Settings caption
  remain for desktops where nothing works. No uninstall path exists to restore the backup from.
- Wayland instant capture: the snapshot screencast's share dialog never opens on its own
  (startup, warmup, background reopen). Without a saved token a user's capture (TrayApp
  TriggerCapture) or Settings' "Allow instant capture" opens it (Platform.Linux
  InstantCapture.RequestAsync); the capture then runs from the stream, a declined dialog takes
  no capture. Core LinuxCapturePolicy: the Screenshot portal never runs on GNOME, elsewhere only
  when the screencast is unsupported (no portal / GStreamer / bus).
- Instant dim on Linux and macOS comes after the capture read, not at the key press (item 42):
  a Wayland/X11 screencast records our windows, and scksnap leaves RoeSnip out only once
  ScreenCaptureKit lists a RoeSnip window, so a dim shown first could land in the screenshot.
  Windows (WDA) dims at the key press. No window is parked off-screen there (mutter may move it
  onto a monitor); the dim and overlay windows are pre-built and shown once.
- Elevated run-at-startup: schtasks/UAC is a Windows concept; the control is hidden on
  Linux/macOS rather than emulated (no root-daemon equivalent is appropriate for a tray app).
- Linux ships its own GStreamer for MP4 (gst/ next to the executable, `helpers/gstreamer/build.sh`:
  GStreamer 1.28 core/base/good/bad, OpenH264, vo-aacenc), used only when the system stack lacks
  a piece the pipelines need or a software H.264 / AAC encoder (`Platform.Linux/GstStack.cs`, one
  whole stack per process). Windows (Media Foundation) and macOS (scksnap, AVFoundation) encode
  MP4 with what the OS provides, so only Linux bundles. Still degrades to GIF-only when neither
  stack loads (glibc older than 2.38 and no system encoder), and on macOS when `scksnap serve`
  cannot run (item 29). The bundled stack has no pipewiresrc: the Wayland screencast then runs
  on the own libpipewire readers only.
- macOS screen-recording indicator: the kept-open snapshot streams (item 29) keep macOS's
  screen-capture indicator on while the tray runs, and macOS 15 may re-ask periodically
  whether scksnap may keep capturing.
- GNOME screen-sharing indicator: the kept-open Wayland screencast (item 27) shows GNOME's
  sharing icon in the top bar for as long as the tray runs; logged once at session open.
- Self-update off Windows needs the AppImage (Linux) or the .app bundle (macOS, item 13e): a
  Linux tar.gz / dev publish folder run, and an AppImage or bundle not yet installed, only get
  the passive new-version notice. The macOS bundle is ad-hoc signed and the signature changes
  every build, so macOS may ask for Screen Recording permission again after an update.
- Windows staging-ring GPU readback (item 20) has no Linux/macOS equivalent; Wayland
  recording crops straight from the screencast stream's newest frame (item 28), macOS GIF
  recording crops the kept-open SCStream frame in the helper and macOS MP4 is recorded by the
  helper itself (item 29); X11 recording pays a full per-frame capture.
- Recording outline Shift/Ctrl move from inside the region (item 39) on GNOME Wayland: the
  outline is an XWayland window, and XWayland learns the modifier state only while one of its own
  windows has keyboard focus, so with a native Wayland app focused Shift/Ctrl reads as not held.
  Equivalent there: a right-button drag on the frame's band moves the region in Setup (Linux
  only). On an X11 session, or with an X11 app focused, Shift/Ctrl works as on Windows.
- WM_SETTINGCHANGE broadcast, HKCU Run key: Windows-only registry/shell concepts, gated to
  Windows. The system screenshot key takeover itself exists on every OS (item 41).
- Tray activation: Windows captures on a double-click in both apps (Avalonia's TrayIcon has only
  Clicked, so two clicks inside the system double-click time count, Core
  `Notifications/TrayDoubleClick.cs`, item 41). macOS and Linux capture on a single click: a menu
  bar status item acts on one click, and StatusNotifierItem hosts send Activate per click.
- ROESNIP_NO_FLASH=1 turns off the Windows flash and the Linux/macOS dim after the capture read
  (item 42).
- Resume-from-sleep re-warm differs per OS (post-sleep resilience pass, see Notes): Windows
  re-provisions WGC; Linux hears logind PrepareForSleep(false) (item 40) and runs one background
  capture only while the screencast is still open (GNOME closes it at lock, and the next capture
  reopens it - never a reopen from the resume); scksnap serve closes its snapshot streams on
  NSWorkspace wake / screen-parameter notifications and reopens them on the next capture (item 29).
  The flash Esc WH_KEYBOARD_LL hook and the flash watchdog's raw SetWindowPos live behind the flash
  architecture, which is itself Windows-only.
- Mixed-DPI portal slicing remains open for the Screenshot-portal
  fallback; the screencast path maps each stream to its monitor and nearest-samples a buffer
  whose size differs from the RandR bounds (logged once), which needs a mixed-DPI rig to verify.

## Notes

- Post-sleep resilience pass (2026-07-17): WPF commits 8f1dd59 / 1c89e0d / b9e0bc1 /
  ee8ad3f / ae4f44a (capture hotkey after PC sleep dimmed the screen but the selector
  stalled/never appeared; UI thread could freeze with a stuck tray menu) ported to this app
  in the same session, per concern:
  (1) Capture+tonemap off the UI thread with a 15 s deadline (AppComposition.CaptureDeadline;
      RunCaptureFlowAsync + pick mode) - abandoned captures dispose their frames in a
      continuation, the gate is freed by the normal finally. One deviation: no
      ClearPendingOverlayTrigger call on the deadline path, because this app has no
      pending-trigger/overlay-pool machinery to clear.
  (2) IdleMemoryTrimmer's collects/finalizer-wait/DXGI-trim hop to a background thread with
      an overlap guard (s_trimRunning); trigger and busy-checks stay on the UI thread.
  (3) PowerModeChanged(Resume) handler in TrayApp (#if WINDOWS; Microsoft.Win32.SystemEvents
      is NOT inbox for a plain net8.0-windows TFM, so the package is referenced explicitly on
      the windows TFM only): notes a 30 s Core CaptureCache grace window (DD failures not
      memoized - the grace landed in Core's CaptureCache, the copy this app's
      FallbackCaptureBackend marks through; the WPF app marks through its own
      src/RoeSnip/Capture/CaptureCache.cs, fixed separately, so nothing double-applies),
      then after a 3 s settle delay invalidates every cached WGC slot under its gate
      (new Platform.Windows WgcCapturer.InvalidateAll) and re-prewarms per monitor, then
      refreshes the monitor cache + flash windows (RefreshMonitorCacheInBackground gained
      the WPF version's prewarmFlash parameter). Non-Windows: no-op (see Platform
      limitations).
  (4) Flash dimmer hardening, all four belts: per-window try/catch in the hide paths,
      pre-claim foreground snapshot + TryRestoreForegroundFromFlash on flash-phase exits,
      Esc-only WH_KEYBOARD_LL hook (new Overlay/FlashEscapeHook.cs) alive from TryShowFlash
      until ReleaseFlash / flash cancel / session start, and the >30 s dead-man watchdog
      force-parking via raw async SetWindowPos on the cached HWND. One structural deviation:
      this app has no session-wide LL keyboard hook (OverlayWindow's ordinary Avalonia
      KeyDown handlers own session keys), so the WPF "session ctor removes the flash hook
      before installing its full hook" hand-off becomes simply disposing the flash hook in
      the OverlaySession ctor.
  (5) ae4f44a's busy balloon ported (rate-limited "capture already in progress" toast on a
      dropped trigger); its DisplaySettingsChanged debounce deliberately NOT ported - this
      app has no DisplaySettingsChanged subscription at all (monitor-set changes are picked
      up lazily by the next trigger's flash cold-build, per
      RefreshMonitorCacheInBackground's doc), so there is no burst rebuild to coalesce and
      no surface to debounce. If a display-change hook is ever added here, add it debounced
      from day one.
- Post-sleep resilience review-fix pass (2026-07-17): WPF commits e952622 / 91135bd /
  81174da / f5a605d (adversarial review findings against the pass above) ported in the same
  session:
  (1) e952622, flash/pool layer: FlashDimmer.ShowAll no longer overwrites
      s_foregroundBeforeClaim when the current foreground is already one of its own flash
      windows (a repeat trigger while the now-off-thread capture pumps could otherwise
      snapshot the first trigger's own claim); TryRestoreForegroundFromFlash refuses a
      flash-window restore target and clears the snapshot after a successful restore. The
      watchdog disarm is generation-checked (s_watchdogGeneration) so a stale tick can't
      cancel a fresh ArmWatchdog. OverlayController.ReleaseFlash's last-out branch clears a
      stale flash-Esc cancel flag, and pick-mode sessions no longer consume it at all. Stale
      "capture blocks the UI thread" comments rewritten to the pumping model. This app has no
      OverlayWindowPool (item 18 landed the flash dimmer alone, scope-reduced per that item's
      own note above) - the WPF diff's PrewarmOverlayPool/ContextIdle-reprovision in-flight-flow
      guards have nothing to port to here.
  (2) 91135bd, capture stack: RoeSnip.Core.Capture.CaptureException gained an init-only
      IndicatesPermanentlyBroken flag; only Platform.Windows's DesktopDuplicationCapturer sets
      it (the all-zero-frame NVIDIA+HDR quirk). Core's FallbackCaptureBackend now persists a
      capturer-slot memo only when a later capturer succeeds AND the failed one's exception has
      the flag set - a transient failure (access lost, a timeout, a deadline-abandoned capture
      still holding a device slot) falls back for that capture only and is never memoized.
      Platform.Windows's WgcCapturer slot gates are wedge-proof the same way as WPF's: a bounded
      6 s AcquireSlotGate orphans a wedged slot and provisions a fresh one, KeepaliveTick
      TryEnter-skips a wedged slot instead of blocking every monitor's keepalive, and
      InvalidateAll bounds its waits and orphans on timeout.
  (3) 81174da, trimmer + teardown: IdleMemoryTrimmer's TrimBody moved off Task.Run onto a
      dedicated RoeSnip-IdleTrim background thread, with a 30 s System.Threading.Timer watchdog
      around GC.WaitForPendingFinalizers that re-opens s_trimRunning and sets
      s_finalizerWaitUnsafe on expiry so later trims skip the finalizer pass. TrayApp now keeps
      its #if WINDOWS PowerModeChanged handler in a field and detaches it in ExitApplication.
      This app has no DisplaySettingsChanged subscription to mirror (per the busy-balloon note
      above) - only the power handler applies here.
  (4) f5a605d, tests: tests/RoeSnip.Core.Tests/FallbackCaptureBackendTests.cs updated to set
      IndicatesPermanentlyBroken = true on the fakes that expect memoization, plus a new
      CaptureAll_TransientPrimaryFailure_FallsBackButIsNotMemoized asserting the primary is
      retried on the second call and the cache stays unmarked.
- Post-sleep resume-detection fix (2026-07-23), both apps: a log audit of the WPF daily
  driver found SystemEvents.PowerModeChanged(Resume) had NEVER fired (10 wakes, 0
  deliveries - .NET's SystemEvents does not map PBT_APMRESUMEAUTOMATIC, the broadcast
  modern wakes actually send), so the whole 2026-07-17 resume re-warm above was dead code
  at runtime. Fix, ported per concern:
  (1) Callback-based PowerRegisterSuspendResumeNotification registration (WPF:
      src/RoeSnip/Interop/SuspendResumeNotifications.cs; App: the Platform.Windows copy)
      hears PBT_APMRESUMEAUTOMATIC + PBT_APMRESUMESUSPEND; the SystemEvents subscription
      stays as a belt and OnSystemResumed dedupes the two sources (10 s TickCount64 window).
      Unregistered in teardown next to the SystemEvents detach.
  (2) Post-resume per-monitor WGC re-prewarm is now PARALLEL (ReprovisionWgcSlots): a
      post-wake-sick capture broker can block item creation on COM server activation for its
      full 120 s timeout (observed live 2026-07-22, CO_E_SERVER_EXEC_FAILURE at exactly
      +120 s), and the old sequential loop serialized that per monitor.
  (3) Late-attaching monitors (every logged wake re-attaches staggered: 1 monitor, then all
      3 about 4 s later, i.e. AFTER the resume settle): WPF covers them by re-provisioning
      WGC slots from the debounced DisplaySettingsChanged refresh
      (RefreshMonitorCacheInBackground gained reprovisionWgc; Prewarm is a no-op on healthy
      slots so it is safe on every display change). This app still has no display-change
      subscription, so its OnSystemResumed runs a single SECOND re-provision pass ~15 s
      after resume instead - the accepted substitute until a display-change hook exists.
- Response-time pass from the owner's 10-day log (2026-11-18), WPF then ported per concern:
  (1) MP4 recording tonemaps into a reused buffer (the GIF path already did): it was a
      per-frame log line (24k of 27k log lines) and a per-frame LOH array. Both apps.
  (2) Cold first capture after the monitors were off (WGC session 470-680 ms on all monitors
      at once; slow share rises with idle time, the power plan blanks displays at 15 min):
      GUID_CONSOLE_DISPLAY_STATE callback (DisplayStateNotifications; WPF Interop, App
      Platform.Windows) re-primes WGC with one throwaway capture per WGC monitor when the
      display turns on, under the capture gate. The WGC log line now splits
      create/start/frame/read (the App app had no WGC line; it has one now). Cause is inferred
      from the power-plan timeout, not yet confirmed by the new split.
  (3) WPF only: the debounced DisplaySettingsChanged refresh re-provisions WGC slots with
      forceReprovision (a re-attached display kept its handle and size, so IsReusable kept a
      stale item: "Cannot access a disposed object" on the next capture). The App app has no
      DisplaySettingsChanged subscription (see above), so nothing to port.
  (4) Idle-trim log line gained private/ws/threads/handles in both apps, to show what grows
      per snip (managed heap stays 5-49 MB; the resident growth is native).
- Core's FallbackCaptureBackend has stale-memo self-healing the WPF CaptureService lacks;
  the port is ahead of WPF there. No action, do not "fix" the divergence backwards.
- The two apps keep deliberately distinct identities everywhere: settings dir
  (%APPDATA%\RoeSnip vs %APPDATA%\RoeSnip.App), mutex/pipe names, Run key value names,
  and (after item 13) install dir and release asset names. Any new named OS object must
  follow the split so both residents can run side by side.
- Both UpdateManagers' install/swap/registry mutation paths (Install, ApplyUpdateAsync,
  CleanupStale*, ProcessPendingSourceCleanup) have no automated test coverage by design  - 
  they touch the real filesystem/registry and a real HTTP endpoint, so each change to that
  code is reviewed by eye instead and, where practical, verified live against a standalone
  install dir (never the user's own resident). This is the "manual review" the two class doc
  comments point at.
- Top-level unhandled-exception handlers (Program.cs Main, both apps): WPF additionally
  registers Application.SetUnhandledExceptionMode(CatchException) + Application.ThreadException,
  since WinForms' message pump otherwise swallows a UI-thread exception and keeps running (a
  never-destabilize violation) rather than surfacing it through AppDomain.UnhandledException.
  Avalonia has no equivalent dispatcher-exception event - its Dispatcher/UI-thread exceptions
  already surface through AppDomain.UnhandledException like any other thread's, so it only
  registers that plus TaskScheduler.UnobservedTaskException. Both log the full exception via
  FileLog and write RoeSnip.Core.Diagnostics.CrashMarker (version + UTC timestamp) before letting
  the process terminate; TaskScheduler.UnobservedTaskException logs only (it does not crash the
  process on .NET 8).
  comments point at.
- Crash-loop guard (hardening item 7, RoeSnip.Core.Updates.UpdateHealthMarker +
  UpdateManager.CheckUpdateHealthAtStartup/CompleteHealthMilestone, both apps): a bad release
  that fails to reach the "tray icon shown plus ~15s of uptime" health milestone three launches
  in a row is auto-restored from the ".old" the swap kept around and the bad version is
  quarantined (CheckForUpdateAsync skips it, cleared automatically once a strictly newer
  release ships). The marker lives in each app's own settings/config directory (never the
  install dir an update swap replaces wholesale) so it survives the swap it guards. Windows
  only on the Avalonia app, matching item 13d - Linux/macOS never self-swap, so there is
  nothing to guard there.
- Update-status breadcrumb (hardening item 8, RoeSnip.Core.Updates.UpdateStatusMarker +
  UpdateManager.RecordLastCheckOutcome/LastCheckSummary, both apps): the last update check's
  outcome (up to date / applied / failed) is overwritten to last-update-status.json in the same
  per-app settings/config directory as the crash-loop marker, then surfaced as one read-only
  line in the About box. Recorded from the periodic auto-apply cycle and the "Check for
  updates" menu item; exists because the unattended auto-update path's only other failure
  signal is a tray balloon/toast that can be silently eaten by the OS, leaving no way to later
  find out what actually happened.
- Compressed transit asset (hardening item 9, RoeSnip.Core.Updates.GzipAssetDecompressor +
  ParsePayload/ParseUpdateInfo + ApplyUpdateCoreAsync, both apps): release.yml gzip -9's each
  Windows exe and attaches it as an ADDITIONAL "<asset>.gz" release asset (measured -60.9%/-61.4%
  on the real binaries) - the plain, uncompressed asset keeps publishing under its exact existing
  name unchanged, so older installs and the asset-name split both stay intact. Both parsers scan
  for the ".gz" name first and fall back to the plain one (protects against a CI slip); the
  chosen asset's OWN digest/size travel together, never mixed across the two. ApplyUpdateCoreAsync
  downloads to a distinct ".exe.new.gz" temp name, verifies size + sha256 against THAT asset's
  digest, then decompresses into the ordinary ".exe.new" slot before the existing swap logic runs
  unchanged; CleanupStaleUpdateFiles/CleanupDownloadLeftover cover the ".gz" temp name too. Does
  not touch the installed-file tradeoff: EnableCompressionInSingleFile stays off, the file on disk
  is byte-identical and uncompressed either way - only the download in transit shrinks. Benefit
  starts with updates FROM the release that first ships both assets onward (the release that
  introduces this can only itself ship uncompressed, since nothing before it can request a ".gz").
- Recording finish flow + copy-to-clipboard (2026-08, both apps: Recording/RecordingChrome.cs,
  RecordingController.cs, RoeSnip.App's RecordingOrchestrator.cs, both AutomationServer.cs, new
  RoeSnip.Core/Clipboard/{DropFilesPayload,ClipboardStaging}.cs and both apps' ReviewCopyHook.cs):
  (a) finishing a take (Save, Copy or Share) no longer silently re-arms the session for another
  one - it parks on an inline "Record another from this area?" prompt in the SAME capture-excluded
  chrome window (the restart-confirm's own precedent, so no second window can bake itself into a
  following take), with "Record another" re-arming to Setup with the same region and "Done" tearing
  down. PrtScr on that prompt means "another", which is what the same key did under the old
  auto-re-arm. (b) A finished take can be copied to the clipboard as a FILE (CF_HDROP on Windows,
  Avalonia's DataFormat.File elsewhere) - there is no animated-image clipboard format anywhere, so
  a GIF/MP4 can only travel as a file reference, which is also why the take is MOVED into a staging
  directory that outlives the session (pruned after a day) rather than handed over as a temp path
  about to be deleted. (c) Chrome buttons are now HIDDEN, not merely disabled, in states where they
  do not apply (Setup shows Start + Cancel only; Save/Copy live in Reviewing; Share only when a
  provider actually resolves), on the user's "buttons should only be shown when relevant" note.
  TWO real bugs were caught only by driving the built app, both fixed and worth remembering:
  GetKeyState reports the CALLING THREAD's input state and always read "Ctrl is up" inside the hook
  (GetAsyncKeyState is the correct API there), and doing the hard stop inline in the hook callback
  hit RPC_E_CANTCALLOUT_ININPUTSYNCCALL (0x8001010D) - a hook callback is an input-synchronous
  context where outgoing COM/WinRT calls are refused, which abandoned the encoder thread and lost
  the take; the work is now always POSTED to the dispatcher.
  Ctrl+C without focus needs a low-level keyboard hook, which is a Windows mechanism - on
  Linux/macOS the Avalonia chrome activates itself on entering Reviewing and handles Ctrl+C (Cmd+C)
  as an ordinary key (`RecordingChrome.TakeKeyboardFocus` / `OnChromeKeyDown`); if the desktop
  refuses the activation, one click on the chrome gives it focus.
- Recording chrome follow-ups (2026-08, both apps' Recording/RecordingChrome.cs +
  ReviewCopyHook.cs), all three on direct user feedback after the flow above shipped:
  (a) Ctrl+C is no longer SWALLOWED by the review hook - it passes through so whatever has focus
  still gets its own copy. Swallowing was the original choice to avoid two writers racing for the
  clipboard, but it could never protect a user who meant to copy something else (the hook copies
  the recording either way), it only stopped the other app doing its job. (b) Everything that
  CONFIGURES a take (audio toggles, quality row, fps row, size estimate) is hidden once a take
  exists rather than shown greyed out - it is all baked into the encoder at Start and cannot be
  changed, so Recording/Reviewing now show just the clock and the live actions. The panel shrinking
  between states is deliberate and preferred over a dead half-panel over the recorded area.
  (c) The action row is ICONS, not text labels: 16x16 stroke paths reusing ToolbarControl's own
  icon vocabulary verbatim for Save/Copy/Share/Cancel, with the former label moved into a tooltip
  (an unnamed control is not discoverable). Explicitly NOT emoji - they render in the system emoji
  font, ignore the control's foreground colour and change shape between OS versions. The finished-
  take prompt's own buttons stay TEXT: they answer a question rather than sitting in an action
  bar, and icons for them would be a guess.
- Finished-take prompt gains "Copy again" and "Save" (2026-09, both apps' Recording/
  RecordingChrome.cs + RecordingController.cs, RoeSnip.App's RecordingOrchestrator.cs, both
  AutomationServer.cs): on direct user feedback - the clipboard is shared state, so anything that
  copies between finishing a take and pasting it wipes the take out, and the only recovery was
  recording it again. The prompt now carries the finished take's real path (the saved file, or the
  clipboard staging copy) and offers both actions on their own row ABOVE the Done/Record another
  answers; neither dismisses the prompt, both re-word it to report what they did. Save COPIES, never
  moves - the same file is what Copy again hands to the clipboard, and a move would leave a
  clipboard entry pointing at nothing. The Windows Ctrl+C review hook now SURVIVES into the prompt
  and routes to Copy again there (it used to be disposed on the way in, back when a finished take
  really was out of reach). A SHARED take is the one case with no path: its only copy is deleted by
  the upload's success callback, so both buttons are hidden rather than left clickable-but-broken -
  the same rule the Share button itself follows. New automation actions `copyagain`/`saveagain`.
  Avalonia port: same two buttons, driven by the orchestrator, whose Save uses Avalonia's own
  SaveFilePickerAsync (built like OverlayController.TryPickSavePathAsync). That does NOT close item
  21e - RecordingSession.SaveOutput still has no dialog, so the REVIEWING-state Save button remains
  ROESNIP_RECORD_AUTOSAVE-only; the prompt's Save can have a picker because it only copies an
  already-finished file instead of finalizing a live take. Verified end to end on Windows only (the
  automation pipe: record -> copy -> copyagain -> CF_HDROP re-checked -> saveagain -> file written,
  staged copy intact); the Avalonia path is compile-verified and unit-tested, not run on Linux/macOS.
- The last STILL capture stays reachable from the tray (2026-09, new
  RoeSnip.Core/Clipboard/LastCapture.cs, both apps' Program.cs + TrayApp.cs + AutomationServer.cs,
  RoeSnip.App's Overlay/ClipboardService.cs): the other half of the finished-take prompt's Copy
  again / Save, for a capture that has no prompt at all. A still's post-capture UI is the overlay's
  own toolbar, and Copy or Save CLOSES the overlay, so the rendered crop used to be gone the moment
  anything else took the clipboard. The resident now keeps it - the pixels, in memory, one at a
  time, replaced by the next capture and dropped on exit (no temp file: the bytes are already what
  went to the clipboard, and a file would be one more thing to prune and to leak) - and the tray
  menu grows "Copy again (W x H, HH:mm)" and "Save last capture" while there is something to act
  on. Both are absent, not greyed out, when nothing is kept. Neither pops a dialog: Save writes
  into the configured save directory under the capture's own roesnip_yyyyMMdd_HHmmss.png name
  (never overwriting an earlier save of the same capture) and the saved balloon/toast hands over
  the folder - a tray menu is a recovery path, not a "where should this go?" moment. New automation
  command `lastcapture` (status|copy|save), live in both apps.
  Two DELIBERATE divergences in the Avalonia port, both forced by what a native menu can do:
  its items are pushed (LastCapture.Changed) rather than refreshed on a menu-opening hook, which a
  NativeMenu does not have; and on X11/XWayland "Copy again" goes through a never-shown helper
  window's clipboard (Avalonia's X11 clipboard is process-wide and serves the selection while the
  resident lives; item 40). "Save last capture" needs no window and is offered everywhere. The new automation
  command `tray` (menu|closemenu), which drops the WinForms menu for a screenshot, is wire-shape
  only in the port for the same reason - the OS owns that menu.
  Verified on Windows through the automation pipe in BOTH apps: capture -> copy -> clipboard
  clobbered with text -> `lastcapture copy` -> the clipboard image comes back byte-identical to the
  first one; `lastcapture save` with and without a path. The WPF tray menu was photographed with
  and without a kept capture (`tray menu` + `screenshot includeExcluded:true`); the port's native
  menu cannot be photographed that way, so its two items are compile-verified and exercised through
  their own methods, not seen on screen. Nothing here is run on Linux/macOS.
- Rebindable Copy and Upload shortcuts in the overlay (2026-09, new
  RoeSnip.Core/Settings/OverlayShortcuts.cs, both apps' settings records, SettingsWindow,
  OverlayWindow and ToolbarControl, the WPF SessionKeyboardHook). Copy was hardwired to Ctrl+C and
  Upload (the toolbar's Share button, an upload to the default provider) had no key at all. Both
  now live in settings.json in the capture hotkey's MOD_*/virtual-key shape
  (CopyShortcut*/UploadShortcut*, defaults Ctrl+C and Ctrl+U) and are set from a new "Snip
  shortcuts" card in Settings. Matching is exact on modifiers and runs ahead of the fixed Ctrl
  keys, so the settings window rejects any binding that would shadow one of those (Esc, Enter,
  Delete/Backspace, arrows, Ctrl+S/Z/Y/A, Ctrl+Shift+Z), the other shortcut, the capture hotkey,
  or a Win-key combination. Upload with no provider configured shows the error balloon and leaves
  the overlay open; the button stays disabled in that state, but a key cannot be. Toolbar tooltips
  name the live bindings. The WPF low-level session hook now reads Shift/Alt/Win as well as Ctrl so
  a rebound combination is claimed without focus (a side effect: Ctrl+Shift+Z through the hook is
  now Redo, as it always was through the focused path). Avalonia divergence: on macOS a stored
  Control binding answers to Cmd (as the fixed shortcuts already do) and is shown as "Cmd+...".
  The recording review's Ctrl+C hook is unchanged: it passes through to the focused app rather than
  owning the key, so it stays on the platform copy chord.
- A failed upload keeps the take reachable (2026-11, both apps' Sharing/ShareFlowPresenter.cs +
  ShareResultWindow, Recording/RecordingChrome.cs, the WPF RecordingController.cs and the port's
  RecordingOrchestrator.cs + RecordingSession, both AutomationServer.cs; shared Core
  ClipboardStaging.StageCopy + Sharing/FileReveal.cs). When a shared take's upload fails or is
  cancelled while its prompt is up, the prompt shows the error with Retry upload, Copy, Save as...
  and Show in folder; the temp take is deleted only on upload success, and Done / Record another
  from there keep it and raise a tray error naming its path. Copy there stages a COPY so a later
  successful retry cannot break the paste. The toast's failure state gains Retry (and Show in folder
  for a recording); a still share retries from the PNG bytes. StartUpload now takes an
  openContent factory (one stream per attempt) and returns a ShareUpload handle. Automation action
  `retryupload` in both apps. Port difference: the session tracks which prompt an upload belongs to
  with TakeChoiceGeneration (the orchestrator owns the upload), where WPF compares the handle.
  Large RoeShare uploads (over 32 MB, chunked) and the upload logging are Core-only, shared by both.
  Not run in either app yet; the port is unit-tested (RecordingSession upload state), not run on
  Linux/macOS.
- Flash phase goes CLICK-THROUGH so hovered content survives the capture (2026-08, both apps'
  Overlay/FlashDimmer.cs + OverlayController.cs, new Overlay/FlashMouseSwallowHook.cs in each).
  Removing the flash's SetForegroundWindow claim (same pass) only fixed the ACTIVATION half of the
  user's "it can't screenshot tooltips" report. The other half is hit testing: the flash is shown
  BEFORE the frame is read, and a topmost window that participates in hit testing steals
  WindowFromPoint from whatever the cursor was over, which drops that window's TrackMouseEvent
  hover state (WM_MOUSELEAVE) and dismisses its tooltip with no dependence on focus at all. The
  flash windows now carry WS_EX_TRANSPARENT, and the input-swallow they used to get for free from
  being hit-testable is restored by FlashMouseSwallowHook - a WH_MOUSE_LL hook with the exact
  lifetime/failure discipline FlashEscapeHook already has, swallowing BUTTONS and wheel only.
  Movement is deliberately passed through: swallowing it would freeze the cursor (the other half of
  the same user report) and would defeat the point, since the window under the cursor needs to keep
  receiving moves to hold its hover state.
  VERIFIED END TO END on Windows, not just reasoned: a WinForms hover tooltip up at the moment the
  hotkey is pressed now appears in the captured frame (scratchpad harness tooltip-e2e.ps1 - it has
  to drive the whole sequence from one detached script, because a tooltip only shows while its own
  window is active and any interactive shell stealing foreground silently invalidates the test).
  Accepted trade-off, deliberately not hidden: the flash phase no longer changes the cursor GLYPH
  (a click-through window is not hit-tested, so the crosshair comes from the real overlay a few
  tens of ms later instead).
- Idle-gap trigger-timing diagnostics (2026-08 idle-latency investigation, both apps'
  AppComposition.RunCaptureFlowAsync in Program.cs + new RoeSnip.Core.Diagnostics.IdleGapLog):
  a field-log investigation into "PrtScr is sometimes slow" found capture-to-overlay latency's
  tail growing with how long the app had sat idle before the hotkey press (real GPU/display
  power-state wake cost - WgcCapturer's IsReusable/TrimCachedDeviceMemory doc comments describe
  the same phenomenon from the capture side), but that correlation was only visible after
  manually cross-referencing timestamps across thousands of log lines. Each app now tracks
  Environment.TickCount64 at the moment a trigger wins CaptureGate (s_lastTriggerStartTicks, not
  shared between the apps - tangled up with each app's own gate/dispatcher plumbing) and appends
  the resulting idle gap (raw ms, via the new shared IdleGapLog.FormatSuffix) to the
  capture-to-overlay line, the "capture did not complete within Ns" abandon line, and a new
  "capture failed on every monitor" FileLog line (that failure previously reached the tray
  balloon but left no trace in roesnip.log). TickCount64, not DateTime/UtcNow, deliberately -
  monotonic and immune to the wall-clock jump a system RTC can exhibit around sleep/resume
  (observed once in the field log). No behavior change beyond the added log text.
- Flash-phase foreground claim removed (WPF only, 2026-08-02, src/RoeSnip/Overlay/FlashDimmer.cs
  ShowAll): a user report ("the app can't see tooltips") traced to FlashDimmer.ShowAll firing a
  best-effort background-thread SetForegroundWindow the instant it presented the instant dim -
  that call was racing ahead of AppComposition.RunCaptureFlowAsync's CaptureAll() ever reading
  pixels, and SetForegroundWindow is exactly the Win32 mechanism comctl32 tooltips and most custom
  hover popups use to self-dismiss (WM_ACTIVATE/WM_ACTIVATEAPP), so anything on screen at
  hotkey-press time was gone before the frame was ever captured. Deleted outright, not deferred:
  the dim's positioning (SWP_NOACTIVATE, unaffected) never needed foreground for its visual effect
  or its input-swallow (topmost + non-click-through hit-testing does that); Esc during the flash
  phase is separately covered by the focus-independent FlashEscapeHook (WH_KEYBOARD_LL); and the
  real overlay session's own ForegroundActivator.Activate("session-start") - a proper 3-tier
  ladder, strictly more robust than the flash's single best-effort call ever was - already claims
  foreground once the session opens, which is always after CaptureAll() has returned frames. Net
  effect: zero change to any latency number this codebase logs (hotkey-to-dim, capture-to-overlay
  - the deleted call was fire-and-forget on a Task.Run queued BEFORE TrayApp.TriggerCapture reads
  its own flashWatch stopwatch, so it was never on that clock). **Scope, stated precisely:** this
  closes the ACTIVATION-triggered dismissal path only (WM_ACTIVATE/WM_ACTIVATEAPP) - a tooltip/
  hover-popup that self-dismisses on OS foreground change now survives. It does NOT guarantee every
  tooltip survives: placing any topmost, non-click-through window over an already-hovering tooltip
  can still make that tooltip's own hover-tracking (TrackMouseEvent) resolve WindowFromPoint(cursor)
  to the new flash window and self-dismiss via WM_MOUSELEAVE, independent of foreground/activation
  entirely - the flash window is still topmost and still covers the cursor the instant it's
  presented. That residual path is NOT closed by this fix; the alternative that
  would close it (rejected for now) is a click-through flash window plus a mouse hook. s_foregroundClaimEpoch /
  InvalidateForegroundClaim / s_foregroundBeforeClaim / TryRestoreForegroundFromFlash are all kept
  as a no-op safety net (see their own doc comments) rather than deleted, in case some future
  change reintroduces a claim without reintroducing this guard alongside it.
  **CORRECTION, verified against the actual Avalonia source (an early planning note claimed "Avalonia has no flash-dimmer subsystem
  at all"): src/RoeSnip.App/Overlay/FlashDimmer.cs DOES have one** - item 18's own note above
  ("New RoeSnip.App/Overlay/FlashDimmer.cs ... ported near-verbatim from the WPF reference's
  src/RoeSnip/Overlay/FlashDimmer.cs") already says so - and it carries this exact same
  best-effort background-thread SetForegroundWindow call in its own ShowAll (same
  s_foregroundClaimEpoch/s_foregroundBeforeClaim/TryRestoreForegroundFromFlash machinery, ported
  verbatim alongside it). **This WPF-only fix therefore did NOT touch it** - the task that made
  this fix was explicitly scoped off src/RoeSnip.App - so the Avalonia app still has the identical
  tooltip/hover-UI-dismissal bug this entry describes fixing on the WPF side. Tracked here as an
  OPEN parity gap requiring the identical deletion (Avalonia ShowAll's own `if (first is not null)
  { ... Task.Run(() => ... SetForegroundWindow(hwnd)); }` block) in a follow-up pass - do not
  mark this item done for both apps until that lands.
  Separately investigated and NOT a bug (see "Capture" in docs/architecture.md): the "cursor becomes unavailable" perception is FlashWindow's crosshair glyph swap
  (Cursor = Cursors.Cross, unrelated to any hide/clip/capture call - there is none on this path)
  combined with the topmost window's deliberate total input-swallow, not an actual cursor
  hide/clip; and DRM/HDCP-protected content rendering black is enforced by the OS/driver
  compositor against every capture consumer (WGC and Desktop Duplication alike), not fixable from
  either capture backend, and this codebase relies on the identical mechanism itself
  (SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE) on its own windows).
- Flash-phase foreground claim removed, Avalonia side (2026-08-02, closes the OPEN parity gap the
  entry directly above flagged): src/RoeSnip.App/Overlay/FlashDimmer.cs's ShowAllCore carried the
  identical best-effort background-thread SetForegroundWindow call the WPF fix above deleted (same
  `if (first is not null) { ...; Task.Run(() => ... SetForegroundWindow(hwnd)); }` shape, ported
  near-verbatim from the WPF reference alongside item 18) - deleted outright, along with the now-dead
  `first`/`FlashWindow? first = null;` bookkeeping that existed only to feed it. Same reasoning as
  the WPF deletion applies unchanged: input-swallow comes from topmost + non-click-through hit-
  testing (Reposition's SWP_NOACTIVATE, untouched); Esc during the flash phase is covered focus-
  independently by this app's own FlashEscapeHook (a WH_KEYBOARD_LL hook, same mechanism as WPF's);
  and the real overlay session already claims foreground once it opens (OverlayController's
  `_activeWindow.Activate()`, always preceded by `FlashDimmer.InvalidateForegroundClaim()` - this app
  has no ForegroundActivator 3-tier ladder the way WPF does, just a plain Avalonia Window.Activate()
  call, which is enough since Avalonia's own Activate() already asks the OS for foreground). Zero
  latency-number impact for the same reason as WPF: the deleted call was fire-and-forget on a
  Task.Run queued before TrayApp.TriggerCapture reads its own flashWatch stopwatch. s_foregroundClaimEpoch /
  InvalidateForegroundClaim / s_foregroundBeforeClaim / TryRestoreForegroundFromFlash are all kept as
  a no-op safety net, matching the WPF side's own reasoning for keeping them. Doc comments updated at
  the class summary, s_foregroundClaimEpoch, TryRestoreForegroundFromFlash, ShowAllCore's removal
  site, and AppShell/TrayApp.cs's TriggerCapture flash-purpose comment - same five touch points the
  WPF fix updated. Both apps are now at parity on this item; no gap remains open.
- Cursor doc-comments-only clarification (2026-08-02, both apps, see "Capture" in docs/architecture.md):
  a user report that "the cursor becomes unavailable" and screenshots never show it turned out to be
  two separate, correct, pre-existing behaviors, not a bug - no functional change on either app.
  Added cross-reference comments only: src/RoeSnip.Platform.Windows/WgcCapturer.cs (the
  `session.IsCursorCaptureEnabled = false` line, same one line WPF's own WgcCapturer.cs already had a
  comment on) and DesktopDuplicationCapturer.cs's class doc (it never reads DXGI's separate pointer-
  shape buffer at all) both now say plainly that screenshots deliberately never include the OS
  cursor, unlike the recording path, which explicitly wants it visible - a shipped, deliberate,
  cross-backend, cross-app product decision. The "cursor unavailable" perception itself needed no
  code fix on either app (see the note directly above): FlashWindow's cursor glyph swap to a
  crosshair, combined with the topmost flash window's deliberate total input-swallow.
- Loupe selection-border preview (2026-08-02, both apps, loupe borders): while
  dragging out a new selection, the Magnifier loupe now also draws the live candidate crop rect's
  edges - mapped through the exact same per-axis affine the pixel-swatch grid already uses - so an
  actively-dragged corner's edges land exactly at the crosshair, letting an edge be aligned to the
  pixel while zoomed in. `Magnifier` gained `SelectionPx`/`ShowSelectionPreview` plus a pure static
  `MapSelectionToLoupeRect` helper (identical name/shape in both apps, factored out specifically so
  the mapping arithmetic is unit-testable without a live rendering surface - new
  MagnifierSelectionPreviewTests.cs in both tests/RoeSnip.Tests and tests/RoeSnip.App.Tests, byte-
  identical test bodies modulo namespace), fed from the same `SetSelection` call site that already
  feeds `SelectionAdorner.SelectionPx` (single source of truth - covers plain NewSelection, the
  spanning distribute path via `SetSpanningLocalSelection`, Move, Resize, and clear-to-null, since
  every one of those already funnels through `SetSelection`) and from each app's own pointer-moved
  handler, which sets `ShowSelectionPreview = _dragMode == DragMode.NewSelection && !_newSelectionPending`
  AFTER its drag-mode switch settles for the frame (not folded into the earlier `Update()`/loupe-
  sample call, which would read one frame stale). Each app reuses its OWN existing on-screen crop-
  edge pen rather than inventing a new style: WPF widened `SelectionAdorner`'s private
  `BorderUnderPen`/`BorderDashPen` fields to `internal` and draws both (its two-tone dark-understroke-
  plus-light-dash look); Avalonia extracted its per-render `new Pen(BorderBrushColor, 1.5)` allocation
  into shared `internal static readonly IPen BorderUnderPen`/`BorderDashPen` fields on
  `SelectionAdorner` (ported from WPF's identical pair: dark under-stroke + light dashes, corner
  L-brackets with `CornerUnderPen`/`CornerPen`, pixel-snap offset) and draws both. The loupe
  preview in `Magnifier` also draws both pens, matching WPF. Both draw the
  border between the swatch grid and the crosshair block (never after the crosshair, which must stay
  the topmost/last-drawn pixel-precision indicator), clipped to exactly the loupe's own square (WPF:
  `PushClip(new RectangleGeometry(...))`; Avalonia: `PushClip(Rect)` directly) so an edge outside the
  sampled window is simply clipped with no artifact. Gated to `DragMode.NewSelection` only in both
  apps, matching each app's existing loupe-visibility behavior during Resize/Move (WPF hides the
  whole magnifier for those drags via `IsMagnifierActive`/explicit `.Hide()` calls; the new flag is
  simply never true during them either way) and excluding the Pixelate tool's own placement loupe
  (that state's `SelectionPx` is the already-confirmed crop rect, not the region being placed, and it
  runs with `_dragMode == DragMode.None`, which the gate already excludes). **Pre-existing, unrelated
  gap noted while touching this code, not introduced or fixed by this pass:** Avalonia's magnifier
  still has no visibility gate at all (it stays up through Resize/Move/annotation drags, unlike
  WPF's `IsMagnifierActive`-gated hide) - tracked as a separate future parity item.
- [x] 25-annotation-crispness: Arrow is one filled outline (sharp swept-back head, tapered tail, tip
  exactly at the end point, head capped at half the length) from `RoeSnip.Core.Overlay.
  AnnotationGeometry.ArrowOutline`; Rectangle uses mitred corners; Rectangle edges and axis-aligned
  Lines snap to whole pixels (`PixelAlign`: odd widths on pixel centres); Freehand/Highlight go
  through `SmoothPath` (quadratic midpoint smoothing). Both apps' `AnnotationLayer.Draw` use the same
  Core helpers, so screen and export match. WPF: tests/RoeSnip.Tests/AnnotationRenderTests.cs;
  Avalonia has no headless render harness (no Avalonia.Headless), so only the shared Core math is
  unit-tested (AnnotationGeometryTests).
- [x] 26-loupe-pointer-speed: every overlay session opens with the loupe at max zoom out (radius 15)
  and the last-used zoom is no longer persisted (`MagnifierSampleRadius` removed from both apps'
  settings; an old settings.json key is ignored). While the loupe is in use (pick mode, no selection
  yet, a NewSelection drag, blur placement) the pointer is slowed to `(2r+1)/31`, floored at 0.1
  (`RoeSnip.Core.Overlay.PointerScaling`, unit-tested in PointerScalingTests). Windows: a
  session-scoped WH_MOUSE_LL hook (WPF `Overlay/PointerScaleHook.cs`; Avalonia
  `RoeSnip.Platform.Windows/PointerSensitivityBackend.cs` behind Core `IPointerSensitivityBackend`)
  scales non-injected moves with a sub-pixel remainder, SetCursorPos to the result (clamped to the
  virtual screen) and swallows the original. Linux (`Platform.Linux/LinuxPointerSpeed.cs`): mutter
  ignores XWarpPointer from XWayland, so the desktop's own pointer speed is changed for the session
  (same curve, mapped through libinput's speed math in Core `PointerSpeedSetting.cs`): an X11 session
  scales each pointer's XInput2 "Coordinate Transformation Matrix" (exact); GNOME on Wayland the
  mouse/touchpad gsettings (a mouse on the adaptive profile goes flat while scaling, since adaptive keeps
  slow moves 1:1 at any speed; exact on flat); KDE on Wayland KWin's per-device D-Bus settings (not run
  on KDE yet); any other Wayland desktop logs `pointer scaling unavailable (...)` once and runs
  unscaled. Originals go to `<config>/pointer-speed-restore.json` before each write and come back when
  the factor returns to 1, at session end, at exit/SIGTERM/SIGINT/SIGHUP/unhandled exception and,
  after a kill, at the next resident start (only while the setting still holds one of our values).
  macOS (`Platform.MacOS/MacPointerScale.cs`, not run on a Mac yet): cursor detached from the mouse,
  listen-only event tap deltas scaled with the remainder, CGWarpMouseCursorPosition; nothing persists.
  Avalonia gates the scaling with WPF's `IsMagnifierActive` rule although its loupe itself is still
  always visible (see 24). Automation: `state` reports `loupeRadius` + `pointerScale` +
  `pointerScaleApplied`, new `zoom {radius}` command shares the wheel's `ApplyLoupeRadius` path in both
  apps.
- [ ] 27-wayland-instant-capture (code landed, live check on GNOME Wayland outstanding): a kept-open
  xdg-desktop-portal ScreenCast session (MONITOR, multiple, cursor hidden, persist_mode=2; restore
  token in `<config>/screencast-snapshot.token`) opened silently by the first capture (tray warmup)
  when a token is saved, else only from Settings' "Allow instant capture" button, one
  GStreamer pipeline per stream (`pipewiresrc ! videoconvert ! BGRx ! appsink max-buffers=1
  drop=true`) keeping the newest sample, so a capture is one copy (`Platform.Linux/
  ScreenCastCapturer.cs`, `ScreenCastSession.cs`, `ScreenCastStream.cs`). Streams map to RandR
  monitors by position/size (`Core/Capture/ScreenCastStreamMapping.cs`). A dead stream or a
  portal Closed signal drops the session and reopens it with the token; a monitor with no
  stream reopens once with the token, then once with the dialog. The Screenshot portal (GNOME
  shutter sound + flash) is a last resort only: it refuses while the screencast is open or
  opening, and inside `Core.Capture.CaptureContext.BeginBackground()`. X11 sessions use XGetImage
  first, the Screenshot portal last.
- [ ] 28-linux-recording (code landed, live check outstanding): MP4 through GStreamer
  (`Platform.Linux/GstMp4Encoder.cs`: appsrc BGRA -> videoconvert -> first H.264 encoder that
  passes a test encode in the order nvh264enc, vah264enc, vaapih264enc, x264enc, openh264enc ->
  h264parse -> mp4mux; AAC via fdkaacenc/avenc_aac/voaacenc/faac, else Opus), audio through
  pulsesrc (mic = default source, system = `@DEFAULT_MONITOR@`, audiomixer when both;
  `GstAudioCaptureDevice.cs`), Wayland region frames cropped from the already-allowed snapshot
  screencast (one share dialog ever; its pixels have no cursor, so the cursor is drawn in from its
  cursor metadata, see 31).
  RecordingCapabilities reports MP4/mic/loopback on Linux only when the
  GStreamer elements exist (the bundled stack has them all; mic/system audio still need the
  system's libpulse). X11 recording uses the polled X11 source with the same encoder.
- [ ] 29-macos-serve-recording (code landed, not yet built or run on a Mac): `scksnap serve`
  (`helpers/scksnap/Sources/Serve.swift`, length-prefixed protocol on stdin/stdout, mirrored by
  `Platform.MacOS/ScksnapProtocol.cs`) is started once by the first capture (tray warmup) and
  restarted after a crash by `ScksnapServer.cs`. Snapshots copy the latest frame of a kept-open
  SCStream per display (`SnapshotStreams.swift`; HDR displays on macOS 15 + Apple Silicon use
  the HDR stream preset, rendered to FP16 extended linear sRGB through Core Image), with
  SCScreenshotManager as the per-display fallback and the one-shot `scksnap capture` process
  behind that. A background (warmup) capture never shows the Screen Recording prompt; a denial
  still surfaces as ScreenRecordingPermissionDeniedException. MP4: the helper records the region
  itself (`Recorder.swift`: SCStream sourceRect + cursor + system audio, microphone through
  AVCaptureSession, mixed into one AAC track, H.264 through AVAssetWriter); pause drops samples
  and closes the gap, the mic is released while paused. The Core seams carry it unchanged
  (`Platform.MacOS/MacRecording.cs`): the region source opens the take, the audio factory records
  the toggles, the MP4 factory starts the recording, FinishAsync finalizes. A denied or
  undecided microphone records the take without it and logs why. GIF takes crop the stream
  frame in the helper (cursor drawn in since item 44). Captures and recordings exclude RoeSnip's
  own windows.
- [ ] 30-toast-at-cursor (code landed, live check outstanding): toasts open 16 DIP down-right of
  the cursor, flipped left/up to stay inside the cursor monitor's work area
  (`Core/Notifications/ToastPlacement.cs`, ToastPlacementTests). WPF: ShareResultWindow via
  GetCursorPos + MonitorFromPoint, sized with that monitor's DPI; the tray balloons stay Windows
  notifications. Avalonia: ShowToast and ShareResultWindow through `AppShell/ToastAnchor.cs`
  (Windows GetCursorPos, macOS NSEvent.mouseLocation, X11 XQueryPointer; Wayland: last pointer
  position an overlay saw, then XQueryPointer through XWayland, then bottom-centre of a monitor).
  On Linux the position is re-applied once 150 ms after opening if the window manager moved it.
  Log: `toast placed at X,Y (cursor|cursor via XWayland|last-known|monitor fallback)`.
- [ ] 31-wayland-cursor-metadata (code landed, live check outstanding): the snapshot screencast
  asks for cursor_mode METADATA (4) when the portal offers it, else HIDDEN; pixels stay
  cursorless. pipewiresrc only turns the cursor meta into a position-only ROI meta and drops
  mutter's cursor-only buffers, so `Platform.Linux/PipeWireCursorReader.cs` links a second
  libpipewire-0.3 input to each node on a second OpenPipeWireRemote fd of the same session (no
  second share dialog; a dup of the gst fd shares its socket and broke both cores live),
  requests SPA_META_Cursor and requeues every buffer at once (`Core/Capture/SpaPod.cs`,
  `SpaCursorMeta.cs`, ScreenCastCursorMetaTests). `ScreenCastCursor` maps it to desktop px.
  Wayland recordings draw the sprite into each region frame (`Core/Recording/CursorCompositor.cs`),
  and a cursor-only move emits a frame, matching Windows recordings. Log:
  `screencast cursor metadata: on (...)|unavailable (<why>)` 3 s after the session opens; the
  recording line ends `cursor from screencast metadata` or `without cursor (...)`.
- [ ] 32-toast-follows-pointer (code landed, live check outstanding): a visible toast moves with
  the pointer at ~60 Hz, only when it moved (`Core/Notifications/ToastFollower.cs`,
  ToastFollowerTests): it holds still while the pointer is closer than its placement gap and
  freezes for good once the pointer is inside it, or within 40 DIP and 4 DIP closer than that gap,
  so it stays clickable. WPF: ShareResultWindow (GetCursorPos, SetWindowPos NOACTIVATE).
  Avalonia: every ToastAnchor.Place window (ShowToast, ShareResultWindow) via Windows
  GetCursorPos, macOS NSEvent, X11 XQueryPointer, Wayland the screencast cursor metadata (no
  probe); Wayland's placement source order is now `cursor (screencast)`, last-known, probe,
  XWayland. Log on close: `toast followed the pointer (N moves, frozen when approached|never approached, source)`.
- [x] 33-updated-notice: the first launch of a self-installed update says "RoeSnip updated to X"
  once (click opens that release's notes), instead of only ever saying an update is available.
  Keyed off the update health marker (`UpdateManager.FirstLaunchAfterUpdate`, AttemptCount 1).
  WPF: TrayApp balloon. Avalonia: TrayApp ShowToast.
- [ ] 34-mixed-dpi-overlay (code landed, mixed-DPI rig check outstanding; issue #1): a parked
  window keeps the DPI of the monitor it was created on, and its move onto a monitor with
  another scale got WM_DPICHANGED's ratio-scaled rect (preview zoomed in, or shrunk into a
  corner). WPF: `Overlay/DpiRectPin.cs` rewrites that rect to the intended bounds (overlay and
  flash windows), each window is moved onto its monitor while still hidden so it takes that DPI
  before the first layout, and OverlayWindow.OnDpiChanged refreshes the scale and DeviceScale*.
  Avalonia: FlashWindow pins the rect through Win32Properties.AddWndProcHookCallback; the
  overlay re-derives its DIP size and scale on ScalingChanged (every OS). Log:
  `overlay window|flash dimmer DPI now N; kept WxH at X,Y`, `overlay for monitor N changed to RenderScaling S`.
- [x] 35-linux-hdr-capture (live-verified on GNOME 50, NVIDIA RTX 5070 Ti, 3 HDR monitors; AMD/Intel and
  KDE unverified): a monitor in HDR mode (mutter DisplayConfig `color-mode` 1, bt2100) is captured
  from mutter's half-float PQ BT.2020 stream instead of its 8-bit tone-mapped copy. GStreamer's
  pipewiresrc cannot negotiate those formats, so `PipeWireHdrReader` is an own libpipewire consumer
  (own OpenPipeWireRemote fd of the kept-open session: no second dialog) offering RGBA_F16 +
  smpte2084/bt2020 as DMA-BUF only; `DmaBufGl` imports each frame through EGL
  (`EGL_EXT_image_dma_buf_import_modifiers`, surfaceless GLES3, on the GPU that drives the monitors)
  into an RGBA16F texture and a capture reads that back. `Core/Color/PqBt2020` turns it into
  linear scRGB with SDR white 203 nits (`SdrWhiteInBufferUnits` 203/80), so the tone-mapper, the
  loupe's nits and the .jxr work as on Windows; the monitor's peak comes from its EDID
  (`Core/Color/EdidHdr`, 1000 nits when unreadable). Recording on an HDR monitor tone-maps the
  region per frame with the Core mapper. Nodes that offer no HDR frame (SDR monitors, GNOME before
  50), a missing EGL/modifier, a dmabuf import failure or `ROESNIP_NO_HDR_CAPTURE=1` stay on the
  8-bit pipeline with one log line. Logs: `HDR screencast capture enabled|off|unavailable (...)`,
  `HDR stream node N negotiated RGBA_F16 ...`, `HDR screencast frame DP-N: hdr readback N ms, pq convert N ms`,
  `screencast node N stays 8-bit (why)`. Limit: HDR turned on after the session opened needs the
  next session open (restart).
- [ ] 36-xplat-jxr-export (Linux live-verified; macOS not built or run on a Mac): the untouched HDR
  original as .jxr on Linux and macOS, behind the same Save HDR button / "Save HDR copy" setting as
  Windows. `Core/Imaging/JxrExport` streams a float TIFF to a temp file and runs the bundled
  jxrlib `JxrEncApp -c 28 -q 1.0` (128bppRGBAFloat, linear scRGB 1.0 = 80 nits, alpha 1, same as
  `JxrWriter`); Fp16 values are rescaled by (SdrWhiteNits/80)/SdrWhiteInBufferUnits (identity on
  Windows and Linux; macOS EDR frames now report SDR white 203 nits). `helpers/jxrenc/build.sh`
  builds it at a pinned commit in release.yml and ships it next to the executable with its licence
  (`ROESNIP_JXRENC_PATH` overrides); without it the button and the auto copy stay off
  (`SupportsHdrExport` follows `JxrExport.IsAvailable`). Round trip checked with JxrDecApp: a
  test pattern's 100 / 203 / 1000 nit bars read back as 1.26 / 2.54 / 11.5 scRGB.
- [x] 37-toast-click-and-10s-cap (Avalonia live-verified on Linux; WPF ported, not built or run here):
  every toast and balloon lifetime goes through `Core/Notifications/ToastDuration.Cap` (max 10 s; the
  share-result window's success auto-dismiss dropped from 15 s to 10 s, still paused while hovered).
  Opening a web page (post-update toast, balloon, share window Open button) goes through
  `Core/Sharing/UrlLauncher`: Linux runs xdg-open then gio open with the AppImage environment stripped
  (`UrlLauncherEnvironment`) and no inherited descriptors, macOS runs open, Windows uses the shell;
  every outcome is logged (`open url (<source>) <url>: <opener> exit N`). Avalonia toasts log
  `toast clicked` and `toast closed after N ms (click|timeout, limit N ms)`.
- [x] 38-wpf-port-2026-12-01 (WPF ported, not built or run here): four Avalonia changes checked
  against the WPF app.
  Recording panel spot: WPF `RecordingChrome.PositionNearSelection` measures its content and keeps
  the first side that fit (below / above / right / left of the selection) across Setup, Recording,
  Reviewing and prompts while it still fits; nothing fits -> the old clamped placement. No
  other-monitor step on Windows: WDA keeps the panel out of the recording.
  Setup resize: WPF already records the resized size (`OnRegionMoved` stores the whole rect and
  `BeginCapture` sizes the recorder from it); no change.
  Loupe: WPF already hides it on MouseLeave/Deactivated, so it shows only on the monitor under the
  pointer; its pixel grid is now one nearest-neighbour bitmap draw like Avalonia's instead of a
  rectangle + brush per pixel.
  Start at login: the installed WPF copy (`%LOCALAPPDATA%\RoeSnip\RoeSnip.exe`) turns RunAtStartup
  on once (WPF settings flag `RunAtStartupDefaulted`; WPF keeps its own settings record, so not
  the Core `LinuxRunAtStartupDefaulted` key); with the elevated startup task installed it only sets
  the flag. Log `start at login turned on (default)`.
- [ ] 39-recording-frame-matches-snip (code landed, not built or run on any OS): the recording
  outline (setup, recording, review) shows the snip overlay's selection frame - same colours,
  1 DIP dark under-line with 3/3 DIP light dashes, 2 DIP corner brackets with a dark outer edge,
  13 DIP arms - instead of a grey dotted line. One geometry for both apps and modes, Core
  `Overlay/SelectionFrame.cs` (whole physical pixels at every scale), drawn by each app's
  `Overlay/SelectionFrameRenderer.cs`. The frame lies outside the selected pixels in both modes
  (snip mode draws an edge flush with the monitor edge inside instead); the outline band grows
  past 8 px when the frame needs it (scale above 2.5). Recording outline per OS:
  | Capability | WPF | Avalonia Windows | Linux | macOS |
  |---|---|---|---|---|
  | Snip-mode frame look | added | added | added | added |
  | Band resize (Setup) / band move (take) | had | had | had | had |
  | Shift/Ctrl move from inside, inner tint only while held | had | added (tint was always on in Setup) | added (input shape follows the key; Wayland limit in Accepted) | added (CGEventSourceFlagsState) |
  | Click-through inner | had | had | had | had |
  | Display change mid-take stops the take | had (stop and save) | added (stop into review) | added | added |
  | Region dragged onto another monitor, spanning recording | had | missing | missing | missing |
  Spanning / cross-monitor recording is not an OS limit: it needs the capture/encode pipeline
  (WPF `SpanningCanvasCompositor`, recorder handoff) ported, a separate item.
- [ ] 40-parity-gaps-2026-12-15 (code landed, not built or run on any OS): eleven gaps from a
  cross-OS audit. "had" = already behaved that way before this item.
  | Gap | WPF | Avalonia Windows | Linux | macOS |
  |---|---|---|---|---|
  | Tray "Copy again" | had | had | added (helper window's clipboard) | had |
  | Own windows kept out of captures (toasts, share result, colour picker) | share result added (WDA) | toast + share result added (WDA) | added (hidden, then wait for a frame without them) | had (SCK excludes the app) |
  | "Show in folder" selects the file | had | had | added (FileManager1.ShowItems, else opens the folder) | had |
  | Folder openers use UrlLauncher's clean environment | n/a | n/a | fixed | n/a |
  | Settings reachable without a tray | n/a (tray) | n/a (tray) | added (desktop action "Settings") | n/a (menu bar tray) |
  | Re-warm after resume from sleep | had | had | added (logind) | had (scksnap reopens on wake) |
  | `capture` / `settings` verbs, `--signal-capture` | verbs added | `--signal-capture` added | `--signal-capture` added | `--signal-capture` added |
  | Annotation text font default | had (Segoe UI) | had | added (installed desktop font) | added |
  | Escape cancels hotkey capture | fixed | fixed | fixed | fixed |
  | Tray-only (no Dock icon) | n/a | n/a | n/a | added (ShowInDock false + LSUIElement) |
  | Automation `toast` / `bench` | added (balloons; bench over CompositionTarget.Rendering) | had | had | had |
  Linux hide-before-capture: `CaptureWindowHider` hides the tracked windows on the UI thread, then
  off it `Platform.Linux/OwnWindowCaptureSync` waits for the X server to report them unmapped
  (XGetWindowAttributes round trip), then on Wayland for every RUNNING screencast node under them to
  present a frame stamped at least one 60 Hz frame after that (idle nodes are woken by the capture
  itself); on X11 it waits two frames of the fastest monitor. Nothing tracked is up: no wait. Log
  `hid N own window(s) for the capture in N ms (...)`. The desktop entry is rewritten on the next
  start of the installed copy (`LinuxDesktopIntegration.EnsureMenuEntry`). The WPF `settings` verb
  sends pipe byte 3; a resident older than this reads it as a capture. The annotation font is
  resolved against installed fonts when the overlay opens; a saved font that is installed is kept,
  settings are never rewritten.
- [ ] 41-hotkey-and-screenshot-key-parity (code landed, not built or run on any OS): the capture
  hotkey, the system screenshot key and the tray click behave alike everywhere.
  | Gap | WPF | Avalonia Windows | Linux | macOS |
  |---|---|---|---|---|
  | Hotkey claims the key (focused app never sees it) | had (RegisterHotKey) | added (RegisterHotKey on its own thread, `Platform.Windows/Win32GlobalHotkey.cs`) | X11 added (XGrabKey with CapsLock/NumLock variants, `Platform.Linux/X11GlobalHotkey.cs`); Wayland had | added (Carbon RegisterEventHotKey, `Platform.MacOS/CarbonGlobalHotkey.cs`) |
  | Refused registration warns (bare PrintScreen toast) | had | added (the OS refusal now sets IsRegistered false) | X11 added (BadAccess) | added (non-zero status) |
  | Pressable default hotkey | had (PrintScreen) | had | had | added: Cmd+Shift+2 (`Core/Settings/HotkeyDefaults.cs`); a saved hotkey is kept |
  | System screenshot key taken over silently, opt-out checkbox, restore on opt-out | added (startup dialog removed, `Core/Settings/SnippingToolTakeover.cs`) | added (same) | GNOME had; KDE added (Spectacle via kglobalaccel, `AppShell/KdeSpectacleTakeover.cs`) | added (Cmd+Shift+3/4/5 off in com.apple.symbolichotkeys, `AppShell/MacScreenshotKeyTakeover.cs`) |
  | Screen Recording denied: toast opens the privacy pane | n/a | n/a | n/a | added |
  | Tray icon capture click | had (double) | added (double) | single (convention) | single (convention) |
  SharpHook no longer runs a hook: it only names keys in Settings. Carbon hotkeys need no
  Accessibility or Input Monitoring permission, so the macOS hotkey asks for none. Windows: on with
  a bare PrintScreen hotkey writes PrintScreenKeyForSnippingEnabled=0 and broadcasts
  WM_SETTINGCHANGE, keeping the original ("absent" or the number) in `PrintScreenSnippingBackup`;
  off (or the hotkey moving off PrintScreen) writes it back, and when Windows then holds bare
  PrintScreen the hotkey becomes Ctrl+PrintScreen. KDE works like GNOME: only actions holding the
  hotkey lose it, originals in `KdeShortcutBackup` (Qt key codes), kglobalaccel `shortcutKeys` /
  `setForeignShortcutKeys` (Plasma 6) or `shortcut` / `setForeignShortcut` (Plasma 5). macOS: ids
  28, 30 and 184 get enabled false through `defaults write ... -dict-add`, originals in
  `MacSymbolicHotkeyBackup` ("" for an absent entry), then `activateSettings -u`. A Mac user who
  already saved settings keeps the PrintScreen hotkey (F13 on a Mac) until they change it.
- [ ] 42-overlay-start-parity (code landed, not built or run on any OS): how the overlay starts.
  | Gap | WPF | Avalonia Windows | Linux | macOS |
  |---|---|---|---|---|
  | Monitor added/removed while running | had (DisplaySettingsChanged, 1 s debounce, forced WGC re-provision, flash + pool rebuild) | added (same event in `AppShell/DisplayChangeWatch.cs`, `WgcCapturer.Prewarm(forceReprovision)`) | added (Avalonia Screens.Changed = XRandR; a Wayland screencast lacking a stream for a monitor is reopened from the token by the next user capture instead of that capture missing it; before: the first capture failed that monitor and reopened for the one after) | added (Screens.Changed refreshes the monitor cache); scksnap had (closes its streams on didChangeScreenParameters, lists displays per request) |
  | Overlay gets the keyboard on a hotkey from a tray process | had (3-tier ForegroundActivator + session WH_KEYBOARD_LL hook with a typing forwarder) | added (tiers 1-2 and the session hook in `Platform.Windows/OverlayForeground.cs`, wired by `Program.RegisterPlatformHooks`, used by `Overlay/OverlayKeyboardFocus.cs`) | had (X11Activation, pager source) | had (Activate; the tray app is activated with the window) |
  | Screen dims at once on the hotkey | had (flash at the key press, WDA-excluded) | had (same) | added (`Overlay/PostCaptureDimmer.cs`: dim right after the capture read, while the tone map and overlay build run) | added (same as Linux) |
  | Overlay windows built before the hotkey | had (OverlayWindowPool: built, shown off-screen and first-rendered per monitor) | added (`Overlay/OverlayWindowPool.cs`: constructed at idle, `OverlayWindow.Initialize` per session; not shown or rendered ahead) | added (same pool; the window is first mapped by the session, so FullScreen + UTILITY are still set before the first map) | added (same pool) |
  Linux/macOS dim timing, measured from the owner's GNOME 50 log (489 triggers, 2026-11-30 to
  2026-12-15, 3 monitors, resident timings): capture p50 30 ms / p90 102 ms, capture-to-overlay
  (capture + tone map) p50 38 / p90 110, first-overlay-visible p50 111 / p90 187 / p99 258. The
  gap between the last two (overlay window build + Show) is 74 ms at p50 and 82 at p90 since
  2026-12-01, the same on warm and cold triggers. A dim after the read can only cover that gap,
  never the capture itself, so it helps every trigger by up to that much and does nothing for a
  slow stream wake; the GNOME key path also spends p50 128 ms starting the `capture` process
  before the resident hears it, which nothing here can cover. Lines: `hotkey-to-dim N ms (after
  the capture read)`, `dim after capture shown on N monitor(s) in N ms`, against
  `first-overlay-visible`. A dim lead under a frame or two once the pool shortens the gap means
  the dim can go (ROESNIP_NO_FLASH=1 to compare). Esc while only the dim is up reaches the app
  behind it (Windows has a flash-phase Esc hook; on Linux the dim is up for about the gap above).
  The Avalonia pool only pre-pays construction (XAML load, controls, the platform window). WPF's
  park-and-first-render stage is left out: Linux needs the type and FullScreen before the first
  map and mutter may pull a parked window onto a monitor; on Windows it would need the WPF
  off-screen move and DPI pin inside OverlayWindow. Log per session: `overlay windows ready in N
  ms (pool H/N)`, refill: `overlay pool built N window(s) in N ms`; compare with
  `first-overlay-visible` before deciding whether the shown/rendered stage is worth porting.
  Each monitor's display bitmap is built on the thread pool while the tone map and dim run
  (`Overlay/DisplayBitmapCache.cs`, every OS); `overlay windows ready` lists per-window stages and
  `overlay stages: place, show, activate+keys` follows. Linux HDR snapshot: the overlay image is
  tone-mapped on the GPU (Linux only; Windows/macOS capture paths already hand over SDR or tone-map
  natively) and the half-float frame is read back lazily (`HDR copy <monitor> read back in N ms`).
  Avalonia Windows ports WPF tiers 1 and 2 only: tier 3 injects an Alt press and stays out (no
  synthetic input). Its hook acts only while no overlay window is the foreground window, swallows
  the fixed overlay keys (`OverlayShortcuts.FixedActionFor`) and the Copy/Upload shortcuts, and
  posts them to the active window's key handling; typing into a text annotation without focus
  is not forwarded (WPF's TextEditKeyForwarder is not ported). Logs `session-start activation via
  ...` / `activation lost`, `overlay key X delivered by the session hook`.
  `DisplayChangeWatch` logs `monitors changed (...)`; Linux adds `screencast snapshot: monitors
  changed, ...`. The Wayland reopen never runs from the event or a background capture: a restore
  that no longer matches can show the share dialog, which may only follow a user's capture.
- [ ] 43-overlay-keys-picker-toasts (code landed, not built or run on any OS): four gaps from a
  read-only audit. "had" = already behaved that way before this item.
  | Gap | WPF | Avalonia Windows | Linux | macOS |
  |---|---|---|---|---|
  | Ctrl+A selects the whole monitor | had; now also drops a spanning selection's shared rect | added | added | added (Cmd+A) |
  | Arrow keys move the selection 1 px (Shift 10 px), Ctrl resizes the right/bottom edge | had; a spanning selection now moves as one rect | added | added | added (Cmd+arrow resizes) |
  | Shift/Ctrl press or release refreshes the grab cursor without a pointer move | had | added | added | added |
  | Palette "Replace..." full colour picker | had (Windows colour dialog) | added (in-repo square, hue strip, hex box, swatches) | added | added |
  | Notifications are a themed toast at the cursor (no focus, out of captures, click action, 10 s cap, follows the pointer) | added (`App/ToastWindow.cs`, replaces shell balloons) | had | had | had |
  | Automation `key` / `palette` | added | added | added | added |
  Keys follow WPF's rules: an open text editor keeps every key but Esc/Enter, the toolbar's size
  box keeps every key (Avalonia now also lets its Enter commit the size instead of confirming the
  snip), a selected annotation only claims Delete/Back/Esc, arrows do nothing mid-drag. Ctrl+A and
  a spanning nudge go through the session's distribute step (as `select` does); a single-monitor
  nudge is clamped to its monitor. Math in Core `Overlay/SelectionNudge.cs`, HSV in
  `Color/ColorFormatting.HsvToRgb`. The WPF session keyboard hook does not claim Ctrl+A or the
  arrows (unchanged), so they need the overlay to hold focus there. Avalonia's ColorView is a
  separate NuGet package, hence the in-repo picker. WPF warnings use the error border, as the
  other app's do.
- [ ] 44-recording-across-monitors-and-cursor (code landed, not built or run on any OS): the last
  recording gaps of a read-only audit. "had" = already behaved that way before this item.
  | Gap | WPF | Avalonia Windows | Linux | macOS |
  |---|---|---|---|---|
  | Record a selection over several monitors | had | added | added (Wayland: one screencast node per monitor; X11: one polled source per monitor) | GIF added; MP4 refused with "MP4 across displays is not available on macOS yet" |
  | Drag a live single-monitor take onto another monitor (handoff) | had | added | added | GIF added; an MP4 take stays on its display |
  | Region left straddling monitors in Setup records as a spanning take | had | added | added | GIF added |
  | Cursor drawn into recordings | had | had | Wayland had; X11 added (XFixesGetCursorImage) | MP4 had; GIF added (helper op 11) |
  Spanning takes: Core `Recording/SpanningCanvasCompositor.cs` (port of the WPF one: per-monitor
  fixed tone map, seam not blended, gap pixels opaque black and repainted when the slots move, slot
  scratch reused, slide-in-place vs rebuild) with `SpanningCanvasCompositorTests`;
  `RecordingSession.EncoderLoopSpanning` ticks at 1/fps like WPF, drains each source to its newest
  frame and stamps the canvas with the newest contributing crop's presented time
  (`SpanningCanvasCompositor.StampFor`); every source keeps its own presentation clock and cadence
  lock. A drag that keeps the monitor set and crop sizes slides the sources; anything else rebuilds
  them 150 ms after the drag settles. Windows sources gained `TryFlushPendingInitialFrame` (a
  static monitor's first WGC frame). The session keeps the selection relative to the monitor it
  was drawn on (`RecordingSession.Monitor`) and moves the take with `HandoffToMonitor`; the
  outline clamps to every monitor's bounding box (`RegionOutline.ConfineTo` for macOS MP4) and the
  chrome sits on the monitor holding most of the selection, never over it on Linux. Automation
  `record` on a spanning selection works with the WPF wire shape (`state.selection` is the
  virtual-desktop rect). Logs: `recording capture started (..., N monitor(s) [spanning])`,
  `recording handed off A -> B`, `spanning recording topology rebuilt`, `spanning encoder loop
  exiting`, X11 `recording cursor from XFixes M.N`.
  macOS MP4 across displays needs the helper to record a canvas, not one SCStream: one SCStream per
  intersected display (each `sourceRect` = that display's crop, cursor on), their CMSampleBuffers
  composited per output tick into one CVPixelBuffer at canvas offsets (newest buffer per display,
  gaps black, the newest contributing buffer's PTS) and appended to the existing AVAssetWriter
  input; `startRecord` would take a display list with per-display crop and canvas offset, and
  `setOrigin` would need the same rebuild rule as the app (restart streams when a crop size
  changes). A mid-take handoff is the same request with one display. macOS GIF cursor: helper op
  11 returns the pointer (CGEvent location -> display pixels) and `NSCursor.currentSystem`'s image
  at the display scale, sent only when its hash changes; the snapshot streams stay cursor-free for
  stills. Not run on a Mac: whether `currentSystem` returns other apps' cursors (I-beam, resize)
  without extra permission is unverified.
- [ ] 45-recording-options (code landed, not built or run on any OS): Settings has a flat Recording
  section (MP4 quality mode / quality / bitrate, encoder, keyframe, audio bitrate; output scale, countdown,
  stop-after, mouse pointer; GIF colours, dither + strength, loop), the recording panel has a "More
  options..." button that opens it, the MP4 fps ceiling is 120 (GIF stays 50), and the size estimate
  follows Bitrate mode and the output scale. Same in the WPF app and the Avalonia app (Windows, Linux,
  macOS). Options are read fresh at each take: output scale area-averages the frames before either
  encoder (macOS MP4: the helper scales), the countdown shows 3-2-1 in the panel clock (Cancel / Escape
  aborts it), stop-after soft-stops to review, the pointer switch is WGC / compositor / helper
  per source. GIF loop is the NETSCAPE repeat count: "Forever" is 0, "Repeat once" plays the clip twice.
  Automation: `state.recording` and `recopts` (docs/testing.md).
- [x] 46-drag-pointer-sampling (code landed, not built or run on any OS): Linux overlay drags (new
  selection, move, resize, annotation, loupe follow) also read the pointer once per rendered frame
  (`Platform.Linux/X11PointerSampler.cs`, XQueryPointer on the overlay's own X connection) and feed it
  through the PointerMoved handler when it moved (`Core/Overlay/PointerSampleGate.cs`), because
  XWayland delivered only ~54 moves/s on a 180 Hz monitor. The drag log line ends `sampled N`.
  Windows (WPF and Avalonia-win) get WM_MOUSEMOVE at full rate: no change. macOS: not changed, no
  throttling measured there (unverified; NSEvent.mouseLocation per frame is the fallback if a Mac
  shows a low `moves` rate in the drag log).
- [x] 47-screen-access-wait (code landed, not built or run on any OS): Linux Wayland only. A user's
  capture waits up to 12 s for a screencast open in flight (silent restore or share dialog) instead of
  failing at 3 s, with a "Waiting for screen access" toast after 700 ms
  (`Core/Capture/ScreenAccessWait.cs`, `ScreenCastSession.Acquire`). The startup restore from the token
  never shows a dialog: no answer in 5 s cancels the portal request (Request.Close), keeps the token,
  retries once after 3 s, then stays closed until a user capture opens it; a resident that replaced
  another waits 3 s before its first restore and the session is closed on exit. Windows (WPF and
  Avalonia) and macOS have no screen-share portal (WDA / WGC and ScreenCaptureKit permission come from
  the OS without a per-session dialog): nothing to port.
- [x] 48-stale-work-area (Avalonia live-verified on Linux): Linux only. After a monitor change the
  toolbar's menus (Record, Share, size, font) could open far from their button, because Avalonia
  cached the previous layout's `_NET_WORKAREA`; `AppShell/ScreenWorkAreas.cs` corrects it once the
  change settles and at every overlay start. Windows (WPF and Avalonia) and macOS read a monitor's
  bounds and work area in one call, so there is nothing to port.
- [ ] 49-smooth-motion (Linux measured in the rig, HDR shader checked on a real GPU with synthetic frames;
  Windows blend tested on a software Direct3D device, no live take; macOS not built or run): a source faster
  than the recording (a 150 fps game at 50 fps) is blended into exactly the chosen rate instead of every Nth
  frame being picked. Timing `Core/Recording/MotionBlendClock.cs` (Swift copy
  `helpers/scksnap/Sources/MotionBlendClock.swift`), pixels on the GPU: Linux `Platform.Linux/DmaBufGlBlend.cs`,
  Windows `Platform.Windows/RegionMotionBlend.cs` (compiled into both apps), macOS MP4 `MotionBlender.swift`.
  Settings > Recording "Smooth fast motion" (`RecSmoothMotion`, on by default). Still picks whole frames:
  macOS GIF (polled one round trip per frame), Linux X11 sessions and streams without DMA-BUF. Windows cannot tell which
  frames changed the region, so a 60 fps video next to something faster is blended too.
- [ ] 50-recording-limits (Linux measured in the rig; Windows and macOS built or parsed only): MP4 1-360 fps
  (GIF stays at 50, the fastest a GIF can state), rate slider stops in `Core/Recording/RecordingRanges.cs`, size
  tiers no longer capped at 16 / 64 Mbps, bitrate to 800 Mbps. GIF frames are encoded in parallel
  (`Core/Recording/Gif/GifFramePipeline.cs`, all apps) and timed in whole centiseconds. A region no H.264
  encoder takes: Linux uses HEVC on the GPU or software H.264, elsewhere it is scaled to 4096x2304. Linux only:
  GNOME's screencast rate limiter is negotiated away (`SpaPod.NoRateLimit`); WGC and ScreenCaptureKit have none.
