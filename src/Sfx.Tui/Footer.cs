using Cellar.Primitives;
using Cellar.Rendering;
using Cellar.Terminal;
using Cellar.Widgets;
using Prompt = Cellar.Widgets.CommandLine;

namespace Sfx.Tui;

/// <summary>
/// The command line (the status line while no prompt is open), and on its right the activity strip, as wide as
/// what it has to show: running changes, and ones that just finished.
/// </summary>
internal sealed class Footer(Prompt line, ActivityStrip strip, Activity activity) : Widget
{
    private readonly List<ActivitySnapshot> _tasks = [];

    public override bool OnEvent(InputEvent e) => strip.OnEvent(e) || line.OnEvent(e);

    public override void Render(Surface surface, Rect area)
    {
        var width = Math.Min(StripWidth(), area.Width / 2);
        line.Render(surface, new Rect(area.X, area.Y, area.Width - width, area.Height));
        strip.Render(surface, width == 0 ? Rect.Empty : new Rect(area.Right - width + 1, area.Y, width - 1, area.Height));
    }

    protected override void VisitChildren(Action<Widget> visit)
    {
        visit(line);
        visit(strip);
    }

    // What the strip draws (glyph, title, percent, why it failed, " · " between), plus a column before it.
    private int StripWidth()
    {
        activity.CopyTo(_tasks);
        var now = activity.Clock.GetUtcNow();
        var width = 0;
        foreach (var task in _tasks)
        {
            var shown = task.IsRunning
                || task.Ended is { } ended && ended + (task.State == ActivityState.Failed ? strip.ShowFailedFor : strip.ShowFinishedFor) > now;
            if (!shown)
            {
                continue;
            }
            width += (width > 0 ? 3 : 1) + 2 + Unicode.StringWidth(task.Title)
                + (task.IsRunning && task.Progress is not null ? 5 : 0)
                + (task.State == ActivityState.Failed && task.Message is { } message ? 2 + Unicode.StringWidth(message) : 0);
        }
        return width;
    }
}
