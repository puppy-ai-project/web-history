using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace HistoryManager.App.Controls;

/// <summary>Observes one NSWindow without replacing Avalonia's delegate.</summary>
internal sealed class MacFullScreen : IDisposable
{
    private const nint FullScreen = 1 << 14, Primary = 1 << 7;
    private readonly nint _window, _observer;
    private readonly Action _changed, _refreshInsets;
    private readonly DispatcherTimer _watchdog = new() { Interval = TimeSpan.FromSeconds(5) };
    private static readonly Dictionary<nint, MacFullScreen> Observers = new();
    private static readonly Callback Notification = OnNotification;
    private static nint _observerClass;
    private static readonly string[] Events = ["WillEnterFullScreen", "DidEnterFullScreen",
        "WillExitFullScreen", "DidExitFullScreen", "DidChangeScreen", "DidResize"];

    public bool Busy { get; private set; }
    public bool Active { get; private set; }
    public bool WasZoomed { get; private set; }
    public bool OptionDown => (Read(objc_getClass("NSEvent"), Sel("modifierFlags")) & (1 << 19)) != 0;

    public static MacFullScreen? Attach(Window owner, Action changed, Action refreshInsets)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (!OperatingSystem.IsMacOS() || owner.TryGetPlatformHandle() is not
            { HandleDescriptor: "NSWindow", Handle: var window } || window == 0)
            return null;
        return new(window, changed, refreshInsets);
    }

    private MacFullScreen(nint window, Action changed, Action refreshInsets)
    {
        _window = window;
        _changed = changed;
        _refreshInsets = refreshInsets;
        EnsureFlag("collectionBehavior", "setCollectionBehavior:", Primary);
        Active = IsFullScreen();
        if (Active) HideEmptyTitleBar();
        if (_observerClass == 0)
        {
            _observerClass = objc_allocateClassPair(objc_getClass("NSObject"), "HistoryManagerWindowObserver", 0);
            foreach (var name in Events)
                if (!class_addMethod(_observerClass, Sel(name + ":"), Marshal.GetFunctionPointerForDelegate(Notification), "v@:@"))
                    throw new InvalidOperationException("Cannot register window observer");
            objc_registerClassPair(_observerClass);
        }
        _observer = Read(_observerClass, Sel("new"));
        Observers.Add(_observer, this);
        foreach (var name in Events)
        {
            var notification = StringValue(objc_getClass("NSString"), Sel("stringWithUTF8String:"), $"NSWindow{name}Notification");
            Subscribe(Center, Sel("addObserver:selector:name:object:"), _observer, Sel(name + ":"), notification, window);
        }
        _watchdog.Tick += (_, _) => Finish();
    }

    private void EnsureFlag(string getter, string setter, nint flag)
    {
        var flags = Read(_window, Sel(getter));
        if ((flags & flag) == 0) Send(_window, Sel(setter), flags | flag);
    }

    // The saved zoom frame can be overwritten during native Space exit.
    // Keep the original window frame only for undoing an explicit Option-click.
    private (PixelPoint Position, Size Size)? _beforeZoom;

    public void ToggleZoom(Window owner)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (Busy || Active) return;
        if (owner.WindowState != WindowState.Maximized)
        {
            _beforeZoom = (owner.Position, owner.ClientSize);
            owner.WindowState = WindowState.Maximized;
            return;
        }

        owner.WindowState = WindowState.Normal;
        if (_beforeZoom is not { } frame) return;
        _beforeZoom = null;
        owner.Width = frame.Size.Width;
        owner.Height = frame.Size.Height;
        owner.Position = frame.Position;
    }

    // AppKit can magnify a clipped snapshot even with native decorations.
    // Move only the off-screen portion into view, without resizing the window.
    public void RevealForEntry(Window owner)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (Active || WasZoomed || owner.Screens.ScreenFromWindow(owner) is not { } screen) return;
        var bounds = screen.Bounds;
        var x = owner.Position.X;
        if (x >= bounds.X && x + owner.ClientSize.Width <= bounds.Right) return;

        var selector = Sel("frame");
        NativeRect frame;
        if (RuntimeInformation.ProcessArchitecture == Architecture.X64)
            ReadFrameX64(out frame, _window, selector);
        else
            frame = ReadFrame(_window, selector);
        if (frame.Width > bounds.Width) return;
        frame.X = Math.Clamp(frame.X, bounds.X, bounds.Right - frame.Width);
        SetFrame(_window, Sel("setFrame:display:animate:"), frame, 1, 1);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public double X, Y, Width, Height; }
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern NativeRect ReadFrame(nint obj, nint sel);
    [DllImport(ObjC, EntryPoint = "objc_msgSend_stret")] private static extern void ReadFrameX64(out NativeRect result, nint obj, nint sel);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern void SetFrame(nint obj, nint sel, NativeRect frame, byte display, byte animate);

    public void Begin(bool zoomed)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (!Active) WasZoomed = zoomed;
        Busy = true;
        _watchdog.Start(); // Failed AppKit transitions may omit the did notification.
        _changed();
    }

    private bool IsFullScreen() => (Read(_window, Sel("styleMask")) & FullScreen) != 0;

    // AppKit hosts the native traffic lights in a separate window in full screen.
    // NoChrome hides the buttons, but their empty host still covers our title bar.
    private void HideEmptyTitleBar()
    {
        var button = StandardButton(_window, Sel("standardWindowButton:"), 0);
        if (button == 0 || (Read(button, Sel("isHidden")) & 1) == 0) return;
        var host = Read(button, Sel("window"));
        if (host == 0 || host == _window) return;
        Send(host, Sel("setIgnoresMouseEvents:"), 1);
        Send(host, Sel("setHasShadow:"), 0);
        Send(host, Sel("setOpaque:"), 0);
        Send(host, Sel("setBackgroundColor:"), Read(objc_getClass("NSColor"), Sel("clearColor")));
        Send(Read(host, Sel("contentView")), Sel("setHidden:"), 1);
    }

    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint StandardButton(nint obj, nint sel, nint button);

    private void Finish()
    {
        _watchdog.Stop();
        Active = IsFullScreen();
        if (Active) HideEmptyTitleBar();
        Busy = false;
        _changed();
    }

    private static void OnNotification(nint observer, nint selector, nint notification)
    {
        if (!Observers.TryGetValue(observer, out var instance)) return;
        if (selector == Sel("DidChangeScreen:") || selector == Sel("DidResize:"))
        {
            if (instance.Active && !instance.Busy) instance._refreshInsets();
        }
        else if (selector == Sel("WillEnterFullScreen:") || selector == Sel("WillExitFullScreen:"))
        {
            if (!instance.Busy) instance.Begin(Read(instance._window, Sel("isZoomed")) != 0);
        }
        else
        {
            // Let Avalonia finish processing its delegate callbacks first.
            Dispatcher.UIThread.Post(() =>
            {
                if (Observers.GetValueOrDefault(observer) == instance && instance.Busy) instance.Finish();
            }, DispatcherPriority.Background);
        }
    }

    public Thickness SafeArea
    {
        get
        {
            if (!Active || !OperatingSystem.IsMacOSVersionAtLeast(11)) return default;
            var view = Read(_window, Sel("contentView"));
            if (view == 0) return default;
            var selector = Sel("safeAreaInsets");
            Insets area;
            if (RuntimeInformation.ProcessArchitecture == Architecture.X64)
                ReadInsetsX64(out area, view, selector);
            else
                area = ReadInsets(view, selector);
            return new(area.Left, area.Top, area.Right, area.Bottom);
        }
    }

    public void Dispose()
    {
        Dispatcher.UIThread.VerifyAccess();
        _watchdog.Stop();
        if (!Observers.Remove(_observer)) return;
        Send(Center, Sel("removeObserver:"), _observer);
        Release(_observer, Sel("release"));
    }

    private static nint Center => Read(objc_getClass("NSNotificationCenter"), Sel("defaultCenter"));
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    [StructLayout(LayoutKind.Sequential)]
    private struct Insets { public double Top, Left, Bottom, Right; }
    private delegate void Callback(nint receiver, nint selector, nint notification);
    [DllImport(ObjC)] private static extern nint objc_getClass(string name);
    [DllImport(ObjC)] private static extern nint objc_allocateClassPair(nint parent, string name, nuint extra);
    [DllImport(ObjC)] private static extern void objc_registerClassPair(nint cls);
    [DllImport(ObjC)] [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool class_addMethod(nint cls, nint selector, nint imp, string types);
    [DllImport(ObjC, EntryPoint = "sel_registerName")] private static extern nint Sel(string name);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint Read(nint obj, nint sel);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern void Send(nint obj, nint sel, nint value);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern void Release(nint obj, nint sel);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint StringValue(nint obj, nint sel, string value);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern void Subscribe(nint obj, nint sel, nint observer, nint callback, nint name, nint window);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern Insets ReadInsets(nint obj, nint sel);
    [DllImport(ObjC, EntryPoint = "objc_msgSend_stret")] private static extern void ReadInsetsX64(out Insets result, nint obj, nint sel);
}
