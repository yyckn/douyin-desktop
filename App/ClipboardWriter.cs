using System.ComponentModel;
using System.Runtime.InteropServices;

namespace MyDouyin;

internal static class ClipboardWriter
{
    private const uint CF_DIB = 8, CF_UNICODETEXT = 13, CF_DIBV5 = 17, GMEM_MOVEABLE = 2;

    internal static Task CopyTextAsync(nint owner, string text)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        var value = text.ReplaceLineEndings("\r\n");
        return WriteAsync(owner, CF_UNICODETEXT, checked((value.Length + 1) * sizeof(char)), address =>
        {
            unsafe
            {
                var destination = new Span<char>((void*)address, value.Length + 1);
                value.AsSpan().CopyTo(destination);
                destination[^1] = '\0';
            }
        });
    }

    internal static Task CopyBitmapAsync(nint owner, int width, int height, byte[] bgra,
        bool preserveAlpha = false, Func<bool>? stillCurrent = null)
    {
        if (width <= 0 || height <= 0 || bgra.Length != checked(width * height * 4))
            throw new InvalidDataException("Invalid bitmap size");
        // Frame captures are BGRX. Preview images may have transparent pixels.
        int header = preserveAlpha ? 124 : 40;
        return WriteAsync(owner, preserveAlpha ? CF_DIBV5 : CF_DIB, checked(header + bgra.Length),
            address => FillDib(address, header, width, height, bgra, preserveAlpha), stillCurrent);
    }

    private static unsafe void FillDib(nint address, int header, int width, int height, byte[] bgra, bool preserveAlpha)
    {
        var info = new Span<int>((void*)address, header / 4);
        info.Clear();
        info[0] = header;
        info[1] = width;
        info[2] = height;
        info[3] = (32 << 16) | 1;
        info[5] = bgra.Length;
        if (preserveAlpha)
        {
            info[4] = 3; // BI_BITFIELDS, BITMAPV5HEADER
            info[10] = 0x00ff0000;
            info[11] = 0x0000ff00;
            info[12] = 0x000000ff;
            info[13] = unchecked((int)0xff000000);
            info[14] = 0x73524742; // LCS_sRGB
            info[27] = 4; // LCS_GM_IMAGES
        }
        var src = MemoryMarshal.Cast<byte, uint>(bgra.AsSpan());
        var dst = new Span<uint>((void*)(address + header), src.Length);
        for (int y = 0; y < height; y++)
        {
            int from = y * width, to = (height - 1 - y) * width;
            if (preserveAlpha) src.Slice(from, width).CopyTo(dst.Slice(to, width));
            else for (int x = 0; x < width; x++) dst[to + x] = src[from + x] | 0xff000000u;
        }
    }

    // Prepare data before acquiring the clipboard. Publish immediately in one
    // transaction, without delayed rendering or reopening the clipboard to flush.
    private static async Task WriteAsync(nint owner, uint format, int size, Action<nint> fill, Func<bool>? stillCurrent = null)
    {
        if (owner == 0) throw new ArgumentException("A clipboard owner is required.", nameof(owner));
        var data = GlobalAlloc(GMEM_MOVEABLE, (nuint)size);
        if (data == 0) throw new OutOfMemoryException();
        try
        {
            var address = GlobalLock(data);
            if (address == 0) throw new Win32Exception(Marshal.GetLastPInvokeError(), "GlobalLock");
            try
            {
                if (format == CF_UNICODETEXT) fill(address);
                else await Task.Run(() => fill(address));
            }
            finally { GlobalUnlock(data); }

            for (int retry = 0; ; retry++)
            {
                if (stillCurrent?.Invoke() == false) throw new OperationCanceledException();
                if (OpenClipboard(owner)) break;
                if (retry == 6) throw new Win32Exception(Marshal.GetLastPInvokeError(), "OpenClipboard");
                await Task.Delay(Math.Min(20 << retry, 240));
            }
            try
            {
                if (!EmptyClipboard()) throw new Win32Exception(Marshal.GetLastPInvokeError(), "EmptyClipboard");
                if (SetClipboardData(format, data) == 0)
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "SetClipboardData");
                data = 0; // Ownership transferred to Windows.
            }
            finally { CloseClipboard(); }
        }
        finally { if (data != 0) GlobalFree(data); }
    }

    [DllImport("kernel32.dll", SetLastError=true)] private static extern nint GlobalAlloc(uint flags, nuint size);
    [DllImport("kernel32.dll", SetLastError=true)] private static extern nint GlobalLock(nint memory);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint memory);
    [DllImport("kernel32.dll")] private static extern nint GlobalFree(nint memory);
    [DllImport("user32.dll", SetLastError=true)] private static extern bool OpenClipboard(nint owner);
    [DllImport("user32.dll", SetLastError=true)] private static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError=true)] private static extern nint SetClipboardData(uint format, nint data);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
}
