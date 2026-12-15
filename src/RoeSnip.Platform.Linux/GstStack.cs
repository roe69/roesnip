using System.Reflection;
using System.Runtime.InteropServices;
using RoeSnip.Core.Recording;
using RoeSnip.Core.Settings;

namespace RoeSnip.Platform.Linux;

/// <summary>Chooses the process's one GStreamer stack (<see cref="GstStackPolicy"/>) before the
/// first gst call: the bundled one is gst/ next to the executable, loaded by path through this
/// assembly's DllImport resolver, with GST_PLUGIN_SYSTEM_PATH_1_0 / GST_PLUGIN_PATH_1_0 /
/// GST_PLUGIN_SCANNER_1_0 pointing into it; each stack keeps its own registry in the cache dir.
/// The variables are set with libc setenv (gst reads the native environment), once, from the
/// module initializer early in Program.Main (setenv races getenv on other threads).
/// UrlLauncherEnvironment strips GST_* from what the app launches.</summary>
internal static class GstStack
{
    private const string LibGst = "libgstreamer-1.0.so.0";
    private const string LibGstApp = "libgstapp-1.0.so.0";
    private const string PluginSubdir = "gst/lib/gstreamer-1.0";
    private const string ScannerSubdir = "gst/libexec/gstreamer-1.0/gst-plugin-scanner";

    [DllImport("libc", EntryPoint = "setenv")]
    private static extern int setenv([MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, int overwrite);
    [DllImport("libc", EntryPoint = "unsetenv")]
    private static extern int unsetenv([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport("libc", EntryPoint = "getenv")]
    private static extern IntPtr getenv([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    private static readonly object s_gate = new();
    private static bool s_selected;
    private static IntPtr s_gst, s_gstApp;

    /// <summary>"bundled (gstreamer 1.28.10, ...)" or "system 1.24 ..."; set by <see cref="Select"/>.</summary>
    public static string Description { get; private set; } = "system (not selected)";

    public static bool IsBundled { get; private set; }

    /// <summary>Path or name to load libgstapp by (NativeLibrary.TryLoad skips the resolver).</summary>
    public static string AppLibrary => IsBundled ? Path.Combine(AppContext.BaseDirectory, "gst", "lib", LibGstApp) : LibGstApp;

    public static void Select()
    {
        lock (s_gate)
        {
            if (s_selected) return;
            s_selected = true;
            try
            {
                SelectCore();
            }
            catch (Exception ex)
            {
                Description = $"system (stack selection failed: {ex.GetType().Name}: {ex.Message})";
            }
        }
    }

    private static void SelectCore()
    {
        string bundleDir = Path.Combine(AppContext.BaseDirectory, "gst");
        string? systemWhy = SystemProblem(out string systemVersion);
        string? overrideValue = Marshal.PtrToStringUTF8(getenv("ROESNIP_GST_STACK"));
        // Loaded only when it may be used: a loaded libgstreamer answers every later dlopen of its
        // soname, so a system stack must never see it.
        string? bundleWhy = GstStackPolicy.Choose(overrideValue, true, systemWhy) == GstStackPolicy.Stack.Bundled
            ? TryLoadBundle(bundleDir) : "not loaded, ROESNIP_GST_STACK=system";
        var stack = GstStackPolicy.Choose(overrideValue, bundleWhy is null, systemWhy);
        string cacheDir = CacheDirectory();
        string arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();

        if (stack == GstStackPolicy.Stack.Bundled)
        {
            IsBundled = true;
            NativeLibrary.SetDllImportResolver(typeof(GstStack).Assembly, Resolve);
            setenv("GST_PLUGIN_SYSTEM_PATH_1_0", Path.Combine(AppContext.BaseDirectory, PluginSubdir), 1);
            setenv("GST_PLUGIN_PATH_1_0", "", 1); // also hides GST_PLUGIN_PATH
            setenv("GST_PLUGIN_SCANNER_1_0", Path.Combine(AppContext.BaseDirectory, ScannerSubdir), 1);
            setenv("GST_REGISTRY_1_0", Path.Combine(cacheDir, $"gstreamer-registry-bundled-{arch}.bin"), 1);
            string stackLine = ReadStackLine(bundleDir);
            Description = $"bundled ({stackLine}); system {systemVersion}: {systemWhy ?? "complete, ROESNIP_GST_STACK=bundled"}";
            return;
        }

        // A child of a bundled process (a self-update relaunch) inherits paths into the old mount.
        foreach (string name in new[] { "GST_PLUGIN_SYSTEM_PATH_1_0", "GST_PLUGIN_PATH_1_0", "GST_PLUGIN_SCANNER_1_0" })
        {
            string? value = Marshal.PtrToStringUTF8(getenv(name));
            if (value is not null && (value.Length == 0 || value.Contains("/gst/lib", StringComparison.Ordinal)))
            {
                unsetenv(name);
            }
        }
        setenv("GST_REGISTRY_1_0", Path.Combine(cacheDir, $"gstreamer-registry-system-{arch}.bin"), 1);
        Description = $"system {systemVersion}" + (systemWhy is null ? "" : $" ({systemWhy}; bundled stack: {bundleWhy})");
    }

    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? path) => name switch
    {
        LibGst => s_gst,
        LibGstApp => s_gstApp,
        _ => IntPtr.Zero,
    };

    /// <summary>Loads the bundled core and app libraries (a glibc older than the build box fails
    /// here, before anything is changed). Null on success, else why not.</summary>
    private static string? TryLoadBundle(string bundleDir)
    {
        string core = Path.Combine(bundleDir, "lib", LibGst);
        if (!File.Exists(core) || !File.Exists(Path.Combine(AppContext.BaseDirectory, ScannerSubdir)))
        {
            return "not present";
        }
        try
        {
            s_gst = NativeLibrary.Load(core);
            s_gstApp = NativeLibrary.Load(Path.Combine(bundleDir, "lib", LibGstApp));
            return null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException)
        {
            if (s_gst != IntPtr.Zero) NativeLibrary.Free(s_gst);
            s_gst = IntPtr.Zero;
            return "does not load: " + ex.Message;
        }
    }

    /// <summary>Null when the system stack is complete, else what it lacks. Looks at files only:
    /// loading the system core would rule out the bundled one for this process.</summary>
    private static string? SystemProblem(out string version)
    {
        version = "not found";
        string? libDir = SystemLibDirs().FirstOrDefault(d => File.Exists(Path.Combine(d, LibGst)));
        if (libDir is null) return "no libgstreamer";
        string real = Path.GetFileName(new FileInfo(Path.Combine(libDir, LibGst)).ResolveLinkTarget(true)?.FullName ?? LibGst);
        int? minor = GstStackPolicy.MinorFromFileName(real);
        version = minor is int m ? $"1.{m}" : "of unknown version";
        if (minor is int old && old < GstStackPolicy.MinSystemMinor) return $"older than 1.{GstStackPolicy.MinSystemMinor}";

        string? custom = Marshal.PtrToStringUTF8(getenv("GST_PLUGIN_SYSTEM_PATH_1_0"))
            ?? Marshal.PtrToStringUTF8(getenv("GST_PLUGIN_SYSTEM_PATH"));
        var pluginDirs = !string.IsNullOrEmpty(custom) && !custom.Contains("/gst/lib", StringComparison.Ordinal)
            ? custom.Split(':', StringSplitOptions.RemoveEmptyEntries)
            : new[] { Path.Combine(libDir, "gstreamer-1.0") };
        var missing = GstStackPolicy.MissingFromSystem(p => pluginDirs.Any(d => File.Exists(Path.Combine(d, $"libgst{p}.so"))));
        return missing.Count == 0 ? null : "lacks " + string.Join(", ", missing);
    }

    private static IEnumerable<string> SystemLibDirs()
    {
        string triplet = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x86_64-linux-gnu",
            Architecture.Arm64 => "aarch64-linux-gnu",
            _ => "",
        };
        if (triplet.Length > 0) yield return "/usr/lib/" + triplet;
        yield return "/usr/lib64";
        yield return "/usr/lib";
    }

    private static string ReadStackLine(string bundleDir)
    {
        try { return File.ReadAllText(Path.Combine(bundleDir, "STACK")).Trim(); }
        catch { return "version unknown"; }
    }

    private static string CacheDirectory()
    {
        string? xdg = Marshal.PtrToStringUTF8(getenv("XDG_CACHE_HOME"));
        string root = !string.IsNullOrEmpty(xdg) && Path.IsPathRooted(xdg)
            ? xdg
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache");
        string dir = Path.Combine(root, ConfigPaths.AppNameLower);
        Directory.CreateDirectory(dir);
        return dir;
    }
}
