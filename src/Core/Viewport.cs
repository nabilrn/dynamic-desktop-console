namespace Ddc;

public enum ViewportMode
{
    VirtualDesktop,
    Native,
}

public enum ViewportFit
{
    Contain,
    ShrinkOnly,
}

public sealed record DesktopViewport
{
    public ViewportMode Mode { get; init; } = ViewportMode.VirtualDesktop;
    public int Width { get; init; } = 1920;
    public int Height { get; init; } = 1080;
    public ViewportFit Fit { get; init; } = ViewportFit.Contain;

    public void Validate()
    {
        if (
            !Enum.IsDefined(Mode)
            || !Enum.IsDefined(Fit)
            || Width is < 320 or > 8192
            || Height is < 200 or > 8192
        )
            throw new InvalidDataException(
                "Use a desktop width of 320–8192 and height of 200–8192."
            );
    }

    // Input is the available client area in physical pixels. Fit never changes the desktop mode.
    public double Scale(double physicalWidth, double physicalHeight)
    {
        double factor = Math.Min(physicalWidth / Width, physicalHeight / Height);
        return Fit == ViewportFit.ShrinkOnly ? Math.Min(1, factor) : factor;
    }

    // In High-FPS mode or with RenderScalePercent < 100, scale down oversized rasterization
    // while keeping a 1280x720 desktop floor so 3x3 on a 98-inch 4K wall never turns blurry.
    public (int Width, int Height) EffectiveSize(
        double physicalWidth,
        double physicalHeight,
        bool performanceMode,
        int renderScalePercent = 100
    )
    {
        int clampedScale = Math.Clamp(renderScalePercent, 50, 100);
        if (
            (!performanceMode && clampedScale >= 100)
            || Mode != ViewportMode.VirtualDesktop
            || physicalWidth <= 0
            || physicalHeight <= 0
        )
            return (Width, Height);
        double baseW = performanceMode ? Math.Max(1280, physicalWidth) : Width;
        double baseH = performanceMode ? Math.Max(720, physicalHeight) : Height;
        double scale = clampedScale / 100.0;
        double maxW = Math.Max(1280, baseW * scale);
        double maxH = Math.Max(720, baseH * scale);
        double down = Math.Min(1.0, Math.Min(maxW / Width, maxH / Height));
        if (down >= 0.999)
            return (Width, Height);
        return (
            Math.Max(320, (int)Math.Round(Width * down)),
            Math.Max(200, (int)Math.Round(Height * down))
        );
    }

    public double ScaleFor(
        double physicalWidth,
        double physicalHeight,
        int effectiveWidth,
        int effectiveHeight
    )
    {
        double factor = Math.Min(physicalWidth / effectiveWidth, physicalHeight / effectiveHeight);
        return Fit == ViewportFit.ShrinkOnly ? Math.Min(1, factor) : factor;
    }
}
