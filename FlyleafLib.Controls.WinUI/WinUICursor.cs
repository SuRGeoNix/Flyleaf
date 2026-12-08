using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI.Input;

namespace FlyleafLib.Controls.WinUI;

internal static class WinUICursor
{
    internal static InputCursor CreateTransparent()
    {
        const int size = 32;
        var andMask = new byte[size * size / 8];
        Array.Fill(andMask, byte.MaxValue);
        nint cursor = CreateCursor(0, 0, 0, size, size, andMask, new byte[andMask.Length]);
        if (cursor == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error());

        try
        {
            var factory = InputCursor.As<IInputCursorStaticsInterop>();
            Marshal.ThrowExceptionForHR(factory.CreateFromHCursor(cursor, out nint result));
            try { return WinRT.MarshalInspectable<InputCursor>.FromAbi(result); }
            finally { Marshal.Release(result); }
        }
        finally { DestroyCursor(cursor); }
    }

    [ComImport, Guid("ac6f5065-90c4-46ce-beb7-05e138e54117"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IInputCursorStaticsInterop
    {
        // The native interface derives from IInspectable.
        void GetIids();
        void GetRuntimeClassName();
        void GetTrustLevel();

        [PreserveSig]
        int CreateFromHCursor(nint cursor, out nint inputCursor);
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern nint CreateCursor(nint instance, int x, int y, int width, int height, byte[] andMask, byte[] xorMask);

    [DllImport("user32.dll")]
    static extern bool DestroyCursor(nint cursor);
}
