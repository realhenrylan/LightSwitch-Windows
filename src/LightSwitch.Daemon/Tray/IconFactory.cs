namespace LightSwitch.Daemon;

internal static class IconFactory
{
    /// <summary>
    /// Loads the app icon from Assets\app.ico, with embedded/system fallback.
    /// Returns whether the caller owns the handle and should call DestroyIcon.
    /// </summary>
    public static (IntPtr Handle, bool OwnsHandle) LoadAppIcon()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
            if (File.Exists(path))
            {
                var icon = NativeMethods.LoadImageW(
                    IntPtr.Zero,
                    path,
                    NativeMethods.IMAGE_ICON,
                    0,
                    0,
                    NativeMethods.LR_LOADFROMFILE | NativeMethods.LR_DEFAULTSIZE);

                if (icon != IntPtr.Zero)
                {
                    return (icon, true);
                }
            }
        }
        catch
        {
            // Fall through to embedded/generic icon.
        }

        var module = NativeMethods.GetModuleHandleW(null);
        if (module != IntPtr.Zero)
        {
            var embedded = NativeMethods.LoadIconW(module, (IntPtr)NativeMethods.IDI_APPLICATION);
            if (embedded != IntPtr.Zero)
            {
                return (embedded, false);
            }
        }

        return (NativeMethods.LoadIconW(IntPtr.Zero, (IntPtr)NativeMethods.IDI_APPLICATION), false);
    }
}
