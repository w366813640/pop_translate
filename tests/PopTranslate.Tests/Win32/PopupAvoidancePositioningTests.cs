using PopTranslate.Core.Contracts;
using PopTranslate.Core.Models;
using PopTranslate.Win32.Windowing;
using Xunit;

namespace PopTranslate.Tests.Win32;

public sealed class PopupAvoidancePositioningTests
{
    [Fact]
    public void PositionAvoidingRect_WhenSpaceOnRight_PlacesPopupToRightAndClampsY()
    {
        var workArea = new ScreenRect(0, 0, 1920, 1040);
        var avoidBounds = new ScreenRect(200, 900, 400, 120);

        var pos = WindowHelperService.PositionAvoidingRect(
            avoidBounds,
            width: 440,
            height: 320,
            workArea: workArea,
            gapPx: 12);

        Assert.Equal(new ScreenPoint(612, 720), pos);
    }

    [Fact]
    public void PositionAvoidingRect_WhenRightOverflowsAndLeftFits_PlacesPopupToLeftAndClampsY()
    {
        var workArea = new ScreenRect(0, 0, 1920, 1040);
        var avoidBounds = new ScreenRect(1200, -30, 400, 200);

        var pos = WindowHelperService.PositionAvoidingRect(
            avoidBounds,
            width: 440,
            height: 320,
            workArea: workArea,
            gapPx: 12);

        Assert.Equal(new ScreenPoint(1200 - 440 - 12, 0), pos);
    }

    [Fact]
    public void PositionAvoidingRect_WhenHorizontalSidesOverflowAndBelowFits_PlacesPopupBelowAndClampsX()
    {
        var workArea = new ScreenRect(0, 0, 1920, 1040);
        var avoidBounds = new ScreenRect(-20, 100, 1650, 300);

        var pos = WindowHelperService.PositionAvoidingRect(
            avoidBounds,
            width: 440,
            height: 320,
            workArea: workArea,
            gapPx: 12);

        Assert.Equal(new ScreenPoint(0, 412), pos);
    }

    [Fact]
    public void PositionAvoidingRect_WhenRightLeftAndBelowOverflowAndAboveFits_PlacesPopupAboveAndClampsX()
    {
        var workArea = new ScreenRect(1200, 0, 720, 1040);
        var avoidBounds = new ScreenRect(1600, 500, 350, 400);

        var pos = WindowHelperService.PositionAvoidingRect(
            avoidBounds,
            width: 440,
            height: 320,
            workArea: workArea,
            gapPx: 12);

        Assert.Equal(new ScreenPoint(1480, 500 - 320 - 12), pos);
    }

    [Fact]
    public void PositionAvoidingRect_WhenNearFullscreenAndNoSideFits_DocksAtBottomRightOfWorkArea()
    {
        var workArea = new ScreenRect(-1920, 0, 1920, 1040);
        var avoidBounds = new ScreenRect(-1880, 40, 1840, 960);

        var pos = WindowHelperService.PositionAvoidingRect(
            avoidBounds,
            width: 440,
            height: 320,
            workArea: workArea,
            gapPx: 12);

        Assert.Equal(new ScreenPoint(workArea.Right - 440 - 12, workArea.Bottom - 320 - 12), pos);
    }

    [Fact]
    public void PositionAvoidingRect_WhenOversizedWindowInFallback_ClampsToWorkAreaOrigin()
    {
        var workArea = new ScreenRect(100, 50, 400, 300);
        var avoidBounds = new ScreenRect(100, 50, 400, 300);

        var pos = WindowHelperService.PositionAvoidingRect(
            avoidBounds,
            width: 600,
            height: 500,
            workArea: workArea,
            gapPx: 12);

        Assert.Equal(new ScreenPoint(100, 50), pos);
    }

    [Fact]
    public void CalculatePopupPositionAvoidingBounds_LiveSystem_MatchesMonitorWorkAreaCalculation()
    {
        var service = new WindowHelperService();
        var primary = service.GetMonitors().First(m => m.IsPrimary);
        var avoidBounds = new ScreenRect(
            primary.WorkArea.X + 40,
            primary.WorkArea.Y + 40,
            Math.Min(200, Math.Max(20, primary.WorkArea.Width / 4)),
            Math.Min(120, Math.Max(20, primary.WorkArea.Height / 4)));

        var actual = service.CalculatePopupPositionAvoidingBounds(avoidBounds, 360, 260, gapPx: 12);
        var expected = WindowHelperService.PositionAvoidingRect(avoidBounds, 360, 260, primary.WorkArea, gapPx: 12);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void InterfaceDefault_CalculatePopupPositionAvoidingBounds_DelegatesToCalculateClampedWindowPosition()
    {
        IWindowHelperService fake = new MinimalFakeWindowHelper();
        var avoidBounds = new ScreenRect(100, 150, 200, 80);

        var pos = fake.CalculatePopupPositionAvoidingBounds(avoidBounds, windowWidthPx: 400, windowHeightPx: 300, gapPx: 16);

        Assert.Equal(new ScreenPoint(avoidBounds.Right + 16, avoidBounds.Bottom + 16), pos);
    }

    private sealed class MinimalFakeWindowHelper : IWindowHelperService
    {
        public IReadOnlyList<MonitorInfo> GetMonitors() => [];
        public MonitorInfo GetMonitorAtPoint(ScreenPoint point) => throw new NotSupportedException();
        public ScreenPoint GetCursorPosition() => default;
        public nint GetForegroundWindowHandle() => nint.Zero;
        public ScreenPoint CalculateClampedWindowPosition(ScreenPoint anchorPoint, int windowWidthPx, int windowHeightPx, int cursorOffsetPx = 12) =>
            new(anchorPoint.X + cursorOffsetPx, anchorPoint.Y + cursorOffsetPx);
        public ScreenPoint CalculateCenteredWindowPosition(ScreenPoint referencePoint, int windowWidthPx, int windowHeightPx) => referencePoint;
        public double GetDpiScaleForWindow(nint windowHandle) => 1.0;
        public void ConfigureNoActivateOverlayWindow(nint windowHandle) { }
        public void ConfigurePopupToolWindow(nint windowHandle, bool hideFromTaskbar = true) { }
        public void SetWindowTopMost(nint windowHandle, bool topMost) { }
        public void MoveAndResizeWindow(nint windowHandle, int x, int y, int width, int height, bool activate = false) { }
        public void ShowWindowNoActivate(nint windowHandle) { }
        public void ForceForegroundWindow(nint windowHandle) { }
    }
}
