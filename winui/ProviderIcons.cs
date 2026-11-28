using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace FluentAgentBar;

// Brand marks sourced from https://svgl.app (Claude AI, OpenAI, Gemini, Cursor
// and Grok icons) and CodexBar (OpenCode). Every mark below is normalised to a 256x256 viewBox so the
// fixed-size hosts in this app can scale them with a single factor.
internal static class ProviderIcons
{
    internal const string ClaudePathData =
        "m50.228 170.321 50.357-28.257.843-2.463-.843-1.361h-2.462l-8.426-.518-28.775-.778-24.952-1.037-24.175-1.296-6.092-1.297L0 125.796l.583-3.759 5.12-3.434 7.324.648 16.202 1.101 24.304 1.685 17.629 1.037 26.118 2.722h4.148l.583-1.685-1.426-1.037-1.101-1.037-25.147-17.045-27.22-18.017-14.258-10.37-7.713-5.25-3.888-4.925-1.685-10.758 7-7.713 9.397.649 2.398.648 9.527 7.323 20.35 15.75L94.817 91.9l3.889 3.24 1.555-1.102.195-.777-1.75-2.917-14.453-26.118-15.425-26.572-6.87-11.018-1.814-6.61c-.648-2.723-1.102-4.991-1.102-7.778l7.972-10.823L71.42 0 82.05 1.426l4.472 3.888 6.61 15.101 10.694 23.786 16.591 32.34 4.861 9.592 2.592 8.879.973 2.722h1.685v-1.556l1.36-18.211 2.528-22.36 2.463-28.776.843-8.1 4.018-9.722 7.971-5.25 6.222 2.981 5.12 7.324-.713 4.73-3.046 19.768-5.962 30.98-3.889 20.739h2.268l2.593-2.593 10.499-13.934 17.628-22.036 7.778-8.749 9.073-9.657 5.833-4.601h11.018l8.1 12.055-3.628 12.443-11.342 14.388-9.398 12.184-13.48 18.147-8.426 14.518.778 1.166 2.01-.194 30.46-6.481 16.462-2.982 19.637-3.37 8.88 4.148.971 4.213-3.5 8.62-20.998 5.184-24.628 4.926-36.682 8.685-.454.324.519.648 16.526 1.555 7.065.389h17.304l32.21 2.398 8.426 5.574 5.055 6.805-.843 5.184-12.962 6.611-17.498-4.148-40.83-9.721-14-3.5h-1.944v1.167l11.666 11.406 21.387 19.314 26.767 24.887 1.36 6.157-3.434 4.86-3.63-.518-23.526-17.693-9.073-7.972-20.545-17.304h-1.36v1.814l4.73 6.935 25.017 37.59 1.296 11.536-1.814 3.76-6.481 2.268-7.13-1.297-14.647-20.544-15.1-23.138-12.185-20.739-1.49.843-7.194 77.448-3.37 3.953-7.778 2.981-6.48-4.925-3.436-7.972 3.435-15.749 4.148-20.544 3.37-16.333 3.046-20.285 1.815-6.74-.13-.454-1.49.194-15.295 20.999-23.267 31.433-18.406 19.702-4.407 1.75-7.648-3.954.713-7.064 4.277-6.286 25.47-32.405 15.36-20.092 9.917-11.6-.065-1.686h-.583L44.07 198.125l-12.055 1.555-5.185-4.86.648-7.972 2.463-2.593 20.35-13.999-.064.065Z";

    internal const string OpenAiPathData =
        "M239.184 106.203a64.716 64.716 0 0 0-5.576-53.103C219.452 28.459 191 15.784 163.213 21.74A65.586 65.586 0 0 0 52.096 45.22a64.716 64.716 0 0 0-43.23 31.36c-14.31 24.602-11.061 55.634 8.033 76.74a64.665 64.665 0 0 0 5.525 53.102c14.174 24.65 42.644 37.324 70.446 31.36a64.72 64.72 0 0 0 48.754 21.744c28.481.025 53.714-18.361 62.414-45.481a64.767 64.767 0 0 0 43.229-31.36c14.137-24.558 10.875-55.423-8.083-76.483Zm-97.56 136.338a48.397 48.397 0 0 1-31.105-11.255l1.535-.87 51.67-29.825a8.595 8.595 0 0 0 4.247-7.367v-72.85l21.845 12.636c.218.111.37.32.409.563v60.367c-.056 26.818-21.783 48.545-48.601 48.601Zm-104.466-44.61a48.345 48.345 0 0 1-5.781-32.589l1.534.921 51.722 29.826a8.339 8.339 0 0 0 8.441 0l63.181-36.425v25.221a.87.87 0 0 1-.358.665l-52.335 30.184c-23.257 13.398-52.97 5.431-66.404-17.803ZM23.549 85.38a48.499 48.499 0 0 1 25.58-21.333v61.39a8.288 8.288 0 0 0 4.195 7.316l62.874 36.272-21.845 12.636a.819.819 0 0 1-.767 0L41.353 151.53c-23.211-13.454-31.171-43.144-17.804-66.405v.256Zm179.466 41.695-63.08-36.63L161.73 77.86a.819.819 0 0 1 .768 0l52.233 30.184a48.6 48.6 0 0 1-7.316 87.635v-61.391a8.544 8.544 0 0 0-4.4-7.213Zm21.742-32.69-1.535-.922-51.619-30.081a8.39 8.39 0 0 0-8.492 0L99.98 99.808V74.587a.716.716 0 0 1 .307-.665l52.233-30.133a48.652 48.652 0 0 1 72.236 50.391v.205ZM88.061 139.097l-21.845-12.585a.87.87 0 0 1-.41-.614V65.685a48.652 48.652 0 0 1 79.757-37.346l-1.535.87-51.67 29.825a8.595 8.595 0 0 0-4.246 7.367l-.051 72.697Zm11.868-25.58 28.138-16.217 28.188 16.218v32.434l-28.086 16.218-28.188-16.218-.052-32.434Z";

    // Source viewBox 296x298, uniformly scaled by 256/298.
    internal const string GeminiPathData =
        "M122.1592 4.1974 c1.9604 -5.3004 9.4857 -5.2154 11.3259 0.1271 l5.1415 14.9219 a158.0706 158.0706 0 0 0 95.5765 97.1159 l16.5833 6.0108 c5.2772 1.9131 5.2884 9.3723 0.0172 11.3009 l-16.6228 6.0839 a158.068 158.068 0 0 0 -94.0628 93.9683 l-6.5057 17.7216 c-1.9252 5.2446 -9.3371 5.2583 -11.282 0.0215 l-6.7934 -18.2946 a158.0671 158.0671 0 0 0 -93.6548 -93.3438 l-16.9218 -6.2187 c-5.242 -1.9269 -5.2557 -9.3354 -0.0215 -11.2812 l17.2525 -6.4146 A158.0654 158.0654 0 0 0 115.3641 22.5761 l6.7952 -18.3787 Z";

    // Source viewBox 466.73x532.09, uniformly scaled by 256/532.09 and centred.
    internal const string CursorPathData =
        "M235.8025 60.5925 L133.3188 1.4241 c-3.2909 -1.9004 -7.3515 -1.9004 -10.6424 0 L20.1975 60.5925 c-2.7664 1.5973 -4.4744 4.5514 -4.4744 7.7509 v119.3133 c0 3.1995 1.708 6.1535 4.4744 7.7509 l102.4837 59.1683 c3.2909 1.9004 7.3515 1.9004 10.6424 0 l102.4837 -59.1683 c2.7664 -1.5973 4.4744 -4.5514 4.4744 -7.7509 v-119.3133 c0 -3.1995 -1.708 -6.1535 -4.4744 -7.7509 h-0.0048 Z M229.3651 73.1257 l-98.933 171.3563 c-0.6688 1.1547 -2.4345 0.6832 -2.4345 -0.6543 v-112.2024 c0 -2.242 -1.198 -4.3157 -3.1417 -5.4415 L27.6885 70.085 c-1.1547 -0.6688 -0.6832 -2.4345 0.6543 -2.4345 h197.8661 c2.8098 0 4.5658 3.0455 3.161 5.48 h-0.0048 Z";

    // Source viewBox 1024x1024, uniformly scaled by 1/4 and centred vertically.
    internal const string GrokPathData =
        "M98.8697 163.0284 L183.9775 99.8476 C188.1498 96.7501 194.1135 97.9584 196.1015 102.7694 C206.565 128.1426 201.8903 158.6346 181.072 179.5704 C160.254 200.5061 131.2877 205.0974 104.8118 194.6406 L75.889 208.1071 C117.3725 236.6219 167.7467 229.5701 199.2252 197.8919 C224.194 172.7821 231.927 138.5556 224.6962 107.6904 L224.7618 107.7561 C214.2763 62.4139 227.3395 44.2899 254.1 7.2295 C254.7325 6.3508 255.3675 5.4721 256 4.5714 L220.786 39.9841 V39.8744 L98.848 163.0504 Z M81.3065 178.3841 C51.532 149.7814 56.6655 105.5154 82.0713 79.9884 C100.8577 61.0956 131.6372 53.3849 158.5065 64.7204 L187.3635 51.3199 C182.1643 47.5414 175.5017 43.4771 167.856 40.6214 C133.2975 26.3199 91.9232 33.4376 63.8308 61.6669 C36.8085 88.8416 28.311 130.6251 42.9032 166.2796 C53.804 192.9271 35.9348 211.7759 17.9346 230.8004 C11.5559 237.5446 5.1554 244.2889 0 251.4286 L81.2848 178.4061 Z";

    // Source viewBox 100x100, uniformly scaled by 2.56; even-odd fill cuts the
    // inner window out of the block.
    internal const string OpenCodePathData =
        "F0 M51.2 30.72 H204.8 V225.28 H51.2 Z M89.6 69.12 H166.4 V184.32 H89.6 Z";

    internal static readonly Color ClaudeBrandColor = Color.FromArgb(255, 217, 119, 87);

    internal static readonly Color GeminiBrandColor = Color.FromArgb(255, 49, 134, 255);

    // The OpenAI, Cursor, Grok and OpenCode marks are monochrome by design and follow the
    // host theme; Claude and Gemini keep their brand colour.
    // Generic ring for plugin providers whose CodexBar SVG is not a plain
    // filled-path drawing.
    internal const string PluginFallbackPathData =
        "F0 M128 28 A100 100 0 1 1 127.99 28 Z M128 76 A52 52 0 1 0 128.01 76 Z";

    internal static string PathDataFor(string? providerName)
    {
        string normalized = AppConfigStore.NormalizeProvider(providerName);
        if (normalized.StartsWith(PluginCatalog.IdPrefix, StringComparison.Ordinal))
        {
            return PluginCatalog.Find(normalized)?.Icon?.Data ?? PluginFallbackPathData;
        }

        return normalized switch
        {
            "claude" => ClaudePathData,
            "gemini" => GeminiPathData,
            "cursor" => CursorPathData,
            "grok" => GrokPathData,
            "opencodego" => OpenCodePathData,
            _ => OpenAiPathData
        };
    }

    internal static Geometry GeometryFor(string providerName)
    {
        return (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), PathDataFor(providerName));
    }

    // The source marks use a 256x256 viewBox; PathIcon and other fixed-size
    // hosts need the geometry pre-scaled to their viewport.
    internal static Geometry IconGeometryFor(string providerName, double size)
    {
        Geometry geometry = GeometryFor(providerName);
        (double minX, double minY, double width, double height) = ViewBoxFor(providerName);
        double scale = size / Math.Max(width, height);
        geometry.Transform = new MatrixTransform
        {
            Matrix = new Matrix(
                scale, 0, 0, scale,
                (-minX * scale) + ((size - (width * scale)) / 2),
                (-minY * scale) + ((size - (height * scale)) / 2))
        };
        return geometry;
    }

    // Built-in marks are pre-normalised to 256x256; plugin marks keep the
    // viewBox of their CodexBar SVG.
    internal static (double MinX, double MinY, double Width, double Height) ViewBoxFor(string? providerName)
    {
        string normalized = AppConfigStore.NormalizeProvider(providerName);
        if (normalized.StartsWith(PluginCatalog.IdPrefix, StringComparison.Ordinal) &&
            PluginCatalog.Find(normalized)?.Icon?.ViewBox is string viewBox)
        {
            double[] parts = viewBox
                .Split([' ', ','], StringSplitOptions.RemoveEmptyEntries)
                .Select(part => double.TryParse(part, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double value) ? value : double.NaN)
                .ToArray();
            if (parts.Length == 4 && parts.All(double.IsFinite) && parts[2] > 0 && parts[3] > 0)
            {
                return (parts[0], parts[1], parts[2], parts[3]);
            }
        }

        return (0, 0, 256, 256);
    }

    internal static Brush BrushForTheme(string providerName, ElementTheme theme)
    {
        return BrandColorFor(providerName) is Color brand
            ? new SolidColorBrush(brand)
            : new SolidColorBrush(MonochromeColor(theme == ElementTheme.Dark));
    }

    internal static Brush BrushFor(string providerName)
    {
        return BrandColorFor(providerName) is Color brand
            ? new SolidColorBrush(brand)
            : new SolidColorBrush(MonochromeColor(TaskbarTheme.IsDark()));
    }

    private static Color? BrandColorFor(string? providerName)
    {
        return AppConfigStore.NormalizeProvider(providerName) switch
        {
            "claude" => ClaudeBrandColor,
            "gemini" => GeminiBrandColor,
            _ => null
        };
    }

    private static Color MonochromeColor(bool dark)
    {
        return dark
            ? Color.FromArgb(255, 255, 255, 255)
            : Color.FromArgb(228, 0, 0, 0);
    }
}
