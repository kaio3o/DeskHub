using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DeskHub;

// 讀出圖片裡的文字，用 Windows 內建的辨識，圖片不會離開這台電腦。
// 直接呼叫 WinRT 的函式表：改用官方包裝要換目標框架，發行檔會多出約 25 MB。這些介面的順序固定不變。
static partial class ImageText
{
    [DllImport("combase.dll")] static extern int RoGetActivationFactory(nint classId, in Guid iid, out nint factory);
    [DllImport("combase.dll", CharSet = CharSet.Unicode)] static extern int WindowsCreateString(string text, int length, out nint handle);
    [DllImport("combase.dll")] static extern int WindowsDeleteString(nint handle);
    [DllImport("combase.dll")] static extern unsafe char* WindowsGetStringRawBuffer(nint handle, out int length);

    static readonly Guid OcrStatics = new("5BFFA85A-3384-3540-9940-699120D428A8");
    static readonly Guid BufferStatics = new("320B7E22-3CB0-4CDF-8663-1D28910065EB");
    static readonly Guid BitmapStatics = new("DF0385DB-672F-4A9D-806E-C2442F343E86");
    static readonly Guid AsyncInfo = new("00000036-0000-0000-C000-000000000046");
    const int Bgra8 = 87;

    static void Check(int hr) => Marshal.ThrowExceptionForHR(hr);
    static unsafe nint* Table(nint x) => *(nint**)x; // 前 6 格是 IInspectable 共用的
    static void Free(nint x) { if (x != 0) Marshal.Release(x); }

    static nint Factory(string name, Guid iid)
    {
        Check(WindowsCreateString(name, name.Length, out var id));
        try { Check(RoGetActivationFactory(id, iid, out var factory)); return factory; }
        finally { WindowsDeleteString(id); }
    }

    static unsafe nint Get(nint x, int slot)
    {
        nint result;
        Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Table(x)[slot])(x, &result));
        return result;
    }

    static unsafe string Text(nint handle)
    {
        try { var p = WindowsGetStringRawBuffer(handle, out var length); return new string(p, 0, length); }
        finally { WindowsDeleteString(handle); }
    }

    // 沒有文字時回傳空字串；null 代表這台電腦沒有可用的辨識語言。
    public static unsafe Task<string?> ReadAsync(BitmapSource image)
    {
        nint statics = 0;
        uint limit;
        try
        {
            statics = Factory("Windows.Media.Ocr.OcrEngine", OcrStatics);
            Check(((delegate* unmanaged[Stdcall]<nint, uint*, int>)Table(statics)[6])(statics, &limit));
        }
        finally { Free(statics); }
        // 截圖的字通常很小，放大後認得比較準
        var side = Math.Max(image.PixelWidth, image.PixelHeight);
        var scale = Math.Min(side < 1600 ? 2.0 : 1.0, (double)limit / side);
        BitmapSource ready = new FormatConvertedBitmap(scale == 1 ? image : new TransformedBitmap(image, new ScaleTransform(scale, scale)), PixelFormats.Bgr32, null, 0); // 剪貼簿圖片的透明度常常是壞的
        var (width, height) = (ready.PixelWidth, ready.PixelHeight);
        var pixels = new byte[width * height * 4];
        ready.CopyPixels(pixels, width * 4, 0);
        return Task.Run(() => Recognize(pixels, width, height));
    }

    static unsafe string? Recognize(byte[] pixels, int width, int height)
    {
        nint buffers = 0, buffer = 0, bitmaps = 0, bitmap = 0, engines = 0, engine = 0, work = 0, info = 0, result = 0, lines = 0;
        try
        {
            engines = Factory("Windows.Media.Ocr.OcrEngine", OcrStatics);
            engine = Get(engines, 10); // TryCreateFromUserProfileLanguages
            if (engine == 0) return null;
            buffers = Factory("Windows.Security.Cryptography.CryptographicBuffer", BufferStatics);
            fixed (byte* p = pixels) Check(((delegate* unmanaged[Stdcall]<nint, uint, byte*, nint*, int>)Table(buffers)[9])(buffers, (uint)pixels.Length, p, &buffer)); // CreateFromByteArray
            bitmaps = Factory("Windows.Graphics.Imaging.SoftwareBitmap", BitmapStatics);
            Check(((delegate* unmanaged[Stdcall]<nint, nint, int, int, int, nint*, int>)Table(bitmaps)[9])(bitmaps, buffer, Bgra8, width, height, &bitmap)); // CreateCopyFromBuffer
            Check(((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)Table(engine)[6])(engine, bitmap, &work)); // RecognizeAsync
            Check(Marshal.QueryInterface(work, AsyncInfo, out info));
            int status;
            for (var waited = 0; ; waited += 15)
            {
                Check(((delegate* unmanaged[Stdcall]<nint, int*, int>)Table(info)[7])(info, &status));
                if (status != 0) break;
                if (waited > 30_000) throw new TimeoutException("辨識超過 30 秒。");
                Thread.Sleep(15);
            }
            result = Get(work, 8); // GetResults，失敗時會回傳原因
            lines = Get(result, 6);
            uint count;
            Check(((delegate* unmanaged[Stdcall]<nint, uint*, int>)Table(lines)[7])(lines, &count));
            var text = new List<string>();
            for (uint i = 0; i < count; i++)
            {
                nint line;
                Check(((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Table(lines)[6])(lines, i, &line));
                try { text.Add(JoinCjk(Text(Get(line, 7)))); }
                finally { Free(line); }
            }
            return string.Join("\n", text).Trim();
        }
        finally { foreach (var x in new[] { lines, result, info, work, engine, engines, bitmap, bitmaps, buffer, buffers }) Free(x); }
    }

    [GeneratedRegex(@"(?<=[\u2E80-\u9FFF\uF900-\uFAFF\uFF00-\uFFEF]) +(?=[\u2E80-\u9FFF\uF900-\uFAFF\uFF00-\uFFEF])")]
    private static partial Regex CjkGap();

    // 辨識結果每個中文字之間都有空白
    internal static string JoinCjk(string line) => CjkGap().Replace(line, "");

    // 剪貼簿圖片讀成一則隨手記。note 是 null 時 Message 說明原因。
    public static async Task<(NoteItem? Note, string Message)> FromClipboardAsync()
    {
        BitmapSource? image;
        try { image = Clipboard.ContainsImage() ? Clipboard.GetImage() : null; }
        catch (ExternalException) { return (null, "剪貼簿正被其他程式使用，再試一次。"); }
        if (image == null) return (null, "剪貼簿裡沒有圖片，先按 Win+Shift+S 截圖。");
        try
        {
            return await ReadAsync(image) switch
            {
                null => (null, "Windows 沒有可用的文字辨識，請在系統設定的語言選項安裝。"),
                "" => (null, "圖片裡沒有找到文字。"),
                var text => (new NoteItem { Title = "截圖文字", Content = text }, "已把截圖文字存成隨手記。"),
            };
        }
        catch (Exception e) when (e is COMException or TimeoutException or InvalidCastException or ArgumentException or UnauthorizedAccessException or DllNotFoundException or OutOfMemoryException)
        {
            Log.Write("截圖轉文字失敗", e);
            return (null, "讀不出這張圖片：" + e.Message);
        }
    }

    // 系統匣選單用：結果用通知顯示。
    public static async void CaptureToNote()
    {
        var (note, message) = await FromClipboardAsync();
        if (note != null)
        {
            Hub.Notes.Add(note);
            Hub.Commit(ChangeSource.Notes, triggerSync: false);
        }
        Toast.Post("截圖轉文字", message, note == null ? "" : note.Content.Length > 120 ? note.Content[..120] + "…" : note.Content, Palette.Res(note == null ? "Error" : "Accent"),
            note == null ? null : () => WorkspaceWindow.Open("sticky"));
    }
}
