using System.Reflection;
using Avalonia.Platform;
using Avalonia.Rendering;
using Avalonia.Rendering.Composition;
using RoeSnip.Core.Diagnostics;

namespace RoeSnip.App.AppShell;

/// <summary>Avalonia 12's X11 backend builds its Compositor from a fixed 60 Hz render loop during
/// platform init (X11Platform.cs), so the overlay and every drag render at 60 fps on a 120 Hz
/// monitor. There is no option for it: right after platform setup, before any window exists, this
/// builds a new Compositor on a faster loop and puts it on the platform, all through internals
/// (AvaloniaLocator, SleepLoopRenderTimer, RenderLoop.FromTimer, AvaloniaX11Platform.Compositor).
/// Any failure leaves Avalonia's own 60 Hz setup in place.</summary>
public static class RenderRate
{
    private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

    public static void ApplyX11(int fps)
    {
        try
        {
            var baseAsm = typeof(IRenderTimer).Assembly;
            var locatorType = baseAsm.GetType("Avalonia.AvaloniaLocator", throwOnError: true)!;
            object locator = locatorType.GetProperty("CurrentMutable", Any)!.GetValue(null)!;
            object timer = Activator.CreateInstance(baseAsm.GetType("Avalonia.Rendering.SleepLoopRenderTimer", throwOnError: true)!,
                Any, null, new object[] { fps }, null)!;
            object loop = baseAsm.GetType("Avalonia.Rendering.RenderLoop", throwOnError: true)!
                .GetMethod("FromTimer", Any)!.Invoke(null, new[] { timer })!;
            BindConstant(locatorType, locator, typeof(IRenderLoop), loop);

            var platformType = Type.GetType("Avalonia.X11.AvaloniaX11Platform, Avalonia.X11", throwOnError: true)!;
            object platform = GetService(locatorType, locator, platformType)
                ?? throw new InvalidOperationException("no X11 platform registered");
            var graphics = (IPlatformGraphics?)GetService(locatorType, locator, typeof(IPlatformGraphics));
            var compositor = (Compositor)typeof(Compositor)
                .GetConstructor(Any, new[] { typeof(IRenderLoop), typeof(IPlatformGraphics), typeof(bool) })!
                .Invoke(new[] { loop, graphics, false });
            platformType.GetProperty("Compositor", Any)!.SetValue(platform, compositor);
            BindConstant(locatorType, locator, typeof(Compositor), compositor);
            FileLog.Write($"RoeSnip: render loop set to {fps} fps (graphics: {graphics?.GetType().Name ?? "software"})");
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: could not raise the render rate ({ex.GetType().Name}: {ex.Message}); Avalonia's 60 fps stays");
        }
    }

    private static object? GetService(Type locatorType, object locator, Type service) =>
        locatorType.GetMethod("GetService", Any, new[] { typeof(Type) })!.Invoke(locator, new object[] { service });

    private static void BindConstant(Type locatorType, object locator, Type service, object value)
    {
        object registration = locatorType.GetMethod("Bind", Any)!.MakeGenericMethod(service).Invoke(locator, null)!;
        registration.GetType().GetMethods(Any).First(m => m.Name == "ToConstant" && m.IsGenericMethodDefinition)
            .MakeGenericMethod(service).Invoke(registration, new[] { value });
    }
}
