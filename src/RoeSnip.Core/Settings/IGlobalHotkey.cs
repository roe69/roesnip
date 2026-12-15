namespace RoeSnip.Core.Settings;

/// <summary>An OS hotkey grab that swallows the key (RegisterHotKey, Carbon RegisterEventHotKey,
/// XGrabKey): the foreground app never sees it. Takes the settings' MOD_*/virtual-key shape;
/// the backend raises its own pressed callback, once per press (no auto-repeat).</summary>
public interface IGlobalHotkey : IDisposable
{
    /// <summary>Replaces any previous grab. False when the OS refused it (another app owns it).</summary>
    bool Register(uint modifiers, uint virtualKey);

    void Unregister();
}
