using SwitchSaveAssistant.Core.Emulators;
using SwitchSaveAssistant.App.Localization;
using Microsoft.Win32;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SwitchSaveAssistant.App;

internal static class SharedGameIconCache
{
    private const int Capacity = 128;
    private static readonly Dictionary<string, BitmapSource> Cache = new(StringComparer.Ordinal);
    private static readonly Queue<string> Order = new();
    private static readonly object Gate = new();

    internal static BitmapSource? Load(string titleId, IEnumerable<string> cacheDirectories, IEnumerable<string>? protectedRoots = null, byte[]? nativeImage = null, IEnumerable<string>? edenShortcutRoots = null)
    {
        var local = new SharedGameIconLibrary(protectedRoots: protectedRoots).Read(titleId);
        if (local is not null && Decode(local) is { } imported) return imported;
        if (nativeImage is not null && Decode(nativeImage, verifyJpeg: true) is { } native) return native;
        if (edenShortcutRoots is not null)
            foreach (var frame in EdenShortcutIconReader.ReadFrames(titleId, edenShortcutRoots))
                if (Decode(frame, verifyIco: true) is { } shortcut) return shortcut;
        var bytes = SharedGameIconReader.Read(titleId, cacheDirectories);
        if (bytes is not null && Decode(bytes) is { } cached) return cached;
        var exported = LocalGameMetadataImport.ImageLibrary(protectedRoots ?? []).Read(titleId);
        return exported is null ? null : Decode(exported);
    }

    // Full pixel decode for explicit local metadata imports, before any persistence.
    internal static void ValidateExportedPng(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        if (decoder.Frames.Count != 1) throw new InvalidDataException("Expected one PNG frame.");
        var frame = decoder.Frames[0];
        if (frame.PixelWidth is <= 0 or > 2048 || frame.PixelHeight is <= 0 or > 2048)
            throw new InvalidDataException("Invalid PNG dimensions.");
        var pixels = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        int stride = checked(pixels.PixelWidth * 4);
        pixels.CopyPixels(new byte[checked(stride * pixels.PixelHeight)], stride, 0);
    }

    private static BitmapSource? Decode(byte[] bytes, bool verifyJpeg = false, bool verifyIco = false)
    {
        var key = (verifyIco ? "EDEN-ICO:" : verifyJpeg ? "NXGL:" : "") + Convert.ToHexString(SHA256.HashData(bytes));
        lock (Gate)
        {
            if (Cache.TryGetValue(key, out var existing)) return existing;
            try
            {
                using var stream = new MemoryStream(bytes, writable: false);
                if (verifyJpeg)
                {
                    var decoder = new JpegBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnDemand);
                    if (decoder.Frames.Count != 1) return null;
                    var frame = decoder.Frames[0];
                    if (frame.PixelWidth is <= 0 or > 2048 || frame.PixelHeight is <= 0 or > 2048) return null;
                    var pixels = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
                    int stride = checked(pixels.PixelWidth * 4);
                    // Force pixel decoding before accepting the cached JPEG.
                    pixels.CopyPixels(new byte[checked(stride * pixels.PixelHeight)], stride, 0);
                    stream.Position = 0;
                }
                BitmapSource image;
                if (verifyIco)
                {
                    var decoder = new IconBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                    if (decoder.Frames.Count != 1) return null;
                    var frame = decoder.Frames[0];
                    int width = bytes[6] == 0 ? 256 : bytes[6];
                    int height = bytes[7] == 0 ? 256 : bytes[7];
                    if (frame.PixelWidth != width || frame.PixelHeight != height) return null;
                    var pixels = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
                    int stride = checked(width * 4);
                    pixels.CopyPixels(new byte[checked(stride * height)], stride, 0);
                    double scale = Math.Min(1.0, 96.0 / Math.Max(width, height));
                    image = scale < 1 ? new TransformedBitmap(pixels, new ScaleTransform(scale, scale)) : pixels;
                }
                else
                {
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.DecodePixelWidth = 96;
                    bitmap.StreamSource = stream;
                    bitmap.EndInit();
                    image = bitmap;
                }
                if (image.PixelWidth <= 0 || image.PixelHeight <= 0 || image.PixelHeight > 2048) return null;
                image.Freeze();
                if (Cache.Count >= Capacity) Cache.Remove(Order.Dequeue());
                Cache.Add(key, image);
                Order.Enqueue(key);
                return image;
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or InvalidOperationException
                or FormatException or InvalidDataException or System.Runtime.InteropServices.COMException) { return null; }
        }
    }

    internal static FrameworkElement CreateEditable(BitmapSource? image, string titleId, string game,
        Window owner, Action<BitmapSource> onImported, IEnumerable<string>? protectedRoots = null)
    {
        var preview = Create(image);
        if (!SharedGameIconLibrary.ValidTitle(titleId)) return preview;
        var hint = LocalizationService.Get("GameIcon_ImportHint");
        var button = new Button { Content = preview, Width = 40, Height = 40, MinWidth = 0, MinHeight = 0,
            Padding = new Thickness(0), BorderThickness = new Thickness(0), Background = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            ToolTip = hint };
        System.Windows.Automation.AutomationProperties.SetName(button, hint + " — " + game);
        button.Click += (_, _) =>
        {
            if (Import(owner, titleId, game, new SharedGameIconLibrary(protectedRoots: protectedRoots)) is { } imported) onImported(imported);
        };
        return button;
    }

    internal static BitmapSource? Import(Window owner, string titleId, string game, SharedGameIconLibrary library)
    {
        var hint = LocalizationService.Get("GameIcon_ImportHint");
        var dialog = new OpenFileDialog { Filter = "PNG / JPEG|*.png;*.jpg;*.jpeg", CheckFileExists = true, Multiselect = false };
        if (dialog.ShowDialog(owner) != true) return null;
        try
        {
            var decoded = Decode(SharedGameIconLibrary.ReadSelectedImage(dialog.FileName))
                ?? throw new InvalidDataException("Invalid image.");
            if (MessageBox.Show(owner, LocalizationService.Format("GameIcon_ConfirmImport", game, titleId),
                hint, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return null;
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(decoded));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            library.ImportPng(titleId, stream.ToArray(), replace: true);
            return decoded;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or InvalidOperationException or FormatException or InvalidDataException or
            System.Security.SecurityException or System.Runtime.InteropServices.COMException)
        {
            MessageBox.Show(owner, LocalizationService.Get("GameIcon_ImportError") + "\n" + ex.Message,
                hint, MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
    }

    internal static FrameworkElement Create(BitmapSource? image)
    {
        var border = new Border { Width = 38, Height = 38, CornerRadius = new CornerRadius(8),
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        border.SetResourceReference(Border.BackgroundProperty, "SystemFillColorAttentionBackgroundBrush");
        if (image is null)
            border.Child = new TextBlock { Text = "🎮", FontSize = 19, HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center };
        else
            border.Child = new Image { Source = image, Stretch = Stretch.UniformToFill,
                Clip = new RectangleGeometry(new Rect(0, 0, 38, 38), 8, 8), Width = 38, Height = 38 };
        return border;
    }
}
