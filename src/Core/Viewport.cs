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
}
