using System.Windows;
using System.Windows.Media;
using MOSMOS.Core.Agents;

namespace MOSMOS.Desktop.ViewModels;

/// <summary>
/// Black workbench WPF visuals for the in-chat loader: one outline glyph per <see cref="AgentOperation"/> and the
/// circular progress arc drawn around it. The arc shares the XAML ring's 44 px canvas.
/// </summary>
public static class AgentOperationVisuals
{
    private const double RingCenter = 22;
    private const double RingRadius = 18;
    private const double MinimumArcFraction = 0.08;

    private static readonly Geometry ThinkingGlyph = Parse("M8,1.8 C5.5,1.8 3.5,3.8 3.5,6.3 C3.5,7.9 4.4,9.2 5.6,10 V11.6 H10.4 V10 C11.6,9.2 12.5,7.9 12.5,6.3 C12.5,3.8 10.5,1.8 8,1.8 Z M6,13.6 H10 M7,15 H9");
    private static readonly Geometry PlanningGlyph = Parse("M2.5,3.2 L3.6,4.3 L5.8,2.1 M7.5,3.5 H14 M2.5,8.2 L3.6,9.3 L5.8,7.1 M7.5,8.5 H14 M2.5,13.2 L3.6,14.3 L5.8,12.1 M7.5,13.5 H14");
    private static readonly Geometry RespondingGlyph = Parse("M2,3 H14 V11.5 H6.5 L3.2,14.2 V11.5 H2 Z M5,6.2 H11 M5,8.7 H9");
    private static readonly Geometry ReadingGlyph = Parse("M4,1.5 H9.5 L12.5,4.5 V14.5 H4 Z M9.5,1.5 V4.5 H12.5 M6,7.5 H10.5 M6,10 H10.5");
    private static readonly Geometry ListingGlyph = Parse("M2,4 H14 M2,8 H14 M2,12 H14");
    private static readonly Geometry SearchingGlyph = Parse("M7,1.5 A5.5,5.5 0 1 1 7,12.5 A5.5,5.5 0 1 1 7,1.5 Z M11,11 L14.5,14.5");
    private static readonly Geometry EditingGlyph = Parse("M2.5,10.5 L10.5,2.5 L13.5,5.5 L5.5,13.5 L1.5,14.5 Z M9,4 L12,7");
    private static readonly Geometry CreatingGlyph = Parse("M4,1.5 H9.5 L12.5,4.5 V14.5 H4 Z M9.5,1.5 V4.5 H12.5 M8.25,7.3 V11.7 M6.05,9.5 H10.45");
    private static readonly Geometry DeletingGlyph = Parse("M2.5,4 H13.5 M5.5,4 V2.5 H10.5 V4 M4,4 L4.8,14 H11.2 L12,4 M6.5,6.5 V11.5 M9.5,6.5 V11.5");
    private static readonly Geometry CommandGlyph = Parse("M2,3.5 L6.5,8 L2,12.5 M8,12.5 H14");
    private static readonly Geometry TestsGlyph = Parse("M6,1.5 H10 M7,1.5 V6.2 L3.5,13 A1,1 0 0 0 4.4,14.5 H11.6 A1,1 0 0 0 12.5,13 L9,6.2 V1.5 M5,10.5 H11");
    private static readonly Geometry BuildingGlyph = Parse("M8,1.5 L14,5 V11 L8,14.5 L2,11 V5 Z M2,5 L8,8.5 L14,5 M8,8.5 V14.5");
    private static readonly Geometry DelegatingGlyph = Parse("M4,3 A1.5,1.5 0 1 1 4,6 A1.5,1.5 0 1 1 4,3 Z M12,1.5 A1.5,1.5 0 1 1 12,4.5 A1.5,1.5 0 1 1 12,1.5 Z M12,11.5 A1.5,1.5 0 1 1 12,14.5 A1.5,1.5 0 1 1 12,11.5 Z M5.5,4.3 L10.5,3 M5.5,5 L10.5,12.5");
    private static readonly Geometry WebSearchGlyph = Parse("M6.5,1.5 A5,5 0 1 1 6.5,11.5 A5,5 0 1 1 6.5,1.5 Z M10.2,10.2 L14.5,14.5 M2,5.5 H11 M6.5,1.5 C4.2,3.8 4.2,9.2 6.5,11.5 M6.5,1.5 C8.8,3.8 8.8,9.2 6.5,11.5");
    private static readonly Geometry WebPageGlyph = Parse("M8,1.8 A6.2,6.2 0 1 1 8,14.2 A6.2,6.2 0 1 1 8,1.8 Z M1.8,8 H14.2 M8,1.8 C5.3,4.5 5.3,11.5 8,14.2 M8,1.8 C10.7,4.5 10.7,11.5 8,14.2");
    private static readonly Geometry ViewingScreenGlyph = Parse("M1.5,3 H14.5 V11.5 H1.5 Z M5,14.2 H11 M8,11.5 V14.2 M4,5.5 H6 M4,7.5 H8");
    private static readonly Geometry ControllingDesktopGlyph = Parse("M4,2 L4,12.5 L7,9.8 L9.2,14 L11,13 L8.8,9.2 L12.5,8.8 Z");
    private static readonly Geometry ReviewingGlyph = Parse("M1.5,8 C3.5,4.5 6,3.5 8,3.5 C10,3.5 12.5,4.5 14.5,8 C12.5,11.5 10,12.5 8,12.5 C6,12.5 3.5,11.5 1.5,8 Z M8,5.8 A2.2,2.2 0 1 1 8,10.2 A2.2,2.2 0 1 1 8,5.8 Z");
    private static readonly Geometry CompactingGlyph = Parse("M2,2.5 H14 L9.5,8 V13.5 L6.5,12 V8 Z");
    private static readonly Geometry RetryingGlyph = Parse("M13,8 A5,5 0 1 1 11.2,4.2 M13,1.5 V4.5 H10");
    private static readonly Geometry WaitingGlyph = Parse("M4,2 H12 M4,14 H12 M4.5,2 C4.5,5.5 6.5,7 8,8 C6.5,9 4.5,10.5 4.5,14 M11.5,2 C11.5,5.5 9.5,7 8,8 C9.5,9 11.5,10.5 11.5,14");
    private static readonly Geometry AskingUserGlyph = Parse("M2,2.5 H14 V10.5 H8.2 L4.5,13.8 V10.5 H2 Z M6.4,5.3 C6.4,4.3 7.1,3.6 8.1,3.6 C9.1,3.6 9.8,4.3 9.8,5.2 C9.8,6.4 8.1,6.6 8.1,7.9 M8.1,9.1 V9.2");
    private static readonly Geometry ToolGlyph = Parse("M8,1.5 L14.5,8 L8,14.5 L1.5,8 Z");

    private static readonly IReadOnlyDictionary<AgentOperation, Geometry> Glyphs = new Dictionary<AgentOperation, Geometry>
    {
        [AgentOperation.Thinking] = ThinkingGlyph,
        [AgentOperation.Planning] = PlanningGlyph,
        [AgentOperation.Responding] = RespondingGlyph,
        [AgentOperation.Reading] = ReadingGlyph,
        [AgentOperation.Listing] = ListingGlyph,
        [AgentOperation.Searching] = SearchingGlyph,
        [AgentOperation.Editing] = EditingGlyph,
        [AgentOperation.Creating] = CreatingGlyph,
        [AgentOperation.Deleting] = DeletingGlyph,
        [AgentOperation.RunningCommand] = CommandGlyph,
        [AgentOperation.RunningTests] = TestsGlyph,
        [AgentOperation.Building] = BuildingGlyph,
        [AgentOperation.Delegating] = DelegatingGlyph,
        [AgentOperation.SearchingWeb] = WebSearchGlyph,
        [AgentOperation.ReadingWeb] = WebPageGlyph,
        [AgentOperation.ViewingScreen] = ViewingScreenGlyph,
        [AgentOperation.ControllingDesktop] = ControllingDesktopGlyph,
        [AgentOperation.Reviewing] = ReviewingGlyph,
        [AgentOperation.Compacting] = CompactingGlyph,
        [AgentOperation.Retrying] = RetryingGlyph,
        [AgentOperation.Waiting] = WaitingGlyph,
        [AgentOperation.AskingUser] = AskingUserGlyph,
        [AgentOperation.Tool] = ToolGlyph,
    };

    public static Geometry GlyphFor(AgentOperation operation) =>
        Glyphs.TryGetValue(operation, out var glyph) ? glyph : ToolGlyph;

    /// <summary>
    /// Builds the clockwise progress arc starting at 12 o'clock. Values below 8% are raised to 8% so the arc remains
    /// visible as a spinner while no token usage has been reported yet; 100% closes a full circle.
    /// </summary>
    public static Geometry BuildRingArc(double fraction) =>
        BuildArc(double.IsNaN(fraction) ? 0.25 : Math.Clamp(fraction, MinimumArcFraction, 1.0));

    /// <summary>
    /// Builds the static context-usage arc for the composer ring: 0 draws nothing, otherwise the clockwise share of
    /// the ring that has been used (100% closes the circle). Unlike the loader spinner there is no minimum sweep.
    /// </summary>
    public static Geometry BuildUsageRingArc(double fraction)
    {
        var clamped = double.IsNaN(fraction) ? 0.0 : Math.Clamp(fraction, 0.0, 1.0);
        return clamped <= 0.0 ? Geometry.Empty : BuildArc(clamped);
    }

    private static Geometry BuildArc(double clamped)
    {
        var sweep = clamped * 360.0;

        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            var start = PointOnRing(0);
            context.BeginFigure(start, isFilled: false, isClosed: false);
            if (clamped >= 0.9999)
            {
                var opposite = PointOnRing(180);
                context.ArcTo(opposite, new Size(RingRadius, RingRadius), 0, false, SweepDirection.Clockwise, true, false);
                context.ArcTo(start, new Size(RingRadius, RingRadius), 0, false, SweepDirection.Clockwise, true, false);
            }
            else
            {
                context.ArcTo(PointOnRing(sweep), new Size(RingRadius, RingRadius), 0, sweep > 180.0, SweepDirection.Clockwise, true, false);
            }
        }

        geometry.Freeze();
        return geometry;
    }

    private static Point PointOnRing(double degrees) =>
        new(
            RingCenter + RingRadius * Math.Cos((degrees - 90.0) * Math.PI / 180.0),
            RingCenter + RingRadius * Math.Sin((degrees - 90.0) * Math.PI / 180.0));

    private static Geometry Parse(string data)
    {
        var geometry = Geometry.Parse(data);
        geometry.Freeze();
        return geometry;
    }
}
