namespace Sparxie.Desktop.Services;

public sealed class SettingsPanelState
{
    public const double DefaultDrawerWidth = 480;
    public const double NarrowWindowThreshold = 640;
    public const double NarrowMinDrawerWidth = 300;
    public const double NarrowSideMargin = 24;

    public bool IsOpen { get; private set; }

    public event Action? Changed;

    /// <summary>宽窗口（>= 640 DIP）固定 480；窄窗口降级为近全宽层，避免控件水平裁切。</summary>
    public static double ComputeDrawerWidth(double windowWidth)
    {
        if (double.IsNaN(windowWidth) || double.IsInfinity(windowWidth) || windowWidth <= 0 || windowWidth >= NarrowWindowThreshold)
        {
            return DefaultDrawerWidth;
        }

        return Math.Min(windowWidth, Math.Max(NarrowMinDrawerWidth, windowWidth - NarrowSideMargin));
    }

    public void Open()
    {
        if (IsOpen)
        {
            return;
        }

        IsOpen = true;
        Changed?.Invoke();
    }

    public void Close()
    {
        if (!IsOpen)
        {
            return;
        }

        IsOpen = false;
        Changed?.Invoke();
    }

    public void Toggle()
    {
        IsOpen = !IsOpen;
        Changed?.Invoke();
    }
}
