using GeminiDesktop.Host;
using GeminiDesktop.Models;
using WinForms = System.Windows.Forms;

namespace GeminiDesktop.Automation;

public sealed class MonitorManager : IDisplayProvider
{
    public List<MonitorInfoDto> GetMonitors(int selectedMonitorIndex = 0)
    {
        var screens = WinForms.Screen.AllScreens;
        // Sort cleanly left-to-right, then top-to-bottom for intuitive spatial ordering,
        // while keeping Display 1 / Primary easy to identify via labels.
        var ordered = screens
            .OrderBy(s => s.Bounds.X)
            .ThenBy(s => s.Bounds.Y)
            .ToList();

        var result = new List<MonitorInfoDto>(ordered.Count);
        for (int i = 0; i < ordered.Count; i++)
        {
            var s = ordered[i];
            int idx = i + 1;
            string posLabel = DescribePosition(s, ordered);
            string primarySuffix = s.Primary ? " · Primary" : string.Empty;
            result.Add(new MonitorInfoDto
            {
                Index = idx,
                DeviceName = s.DeviceName,
                Label = $"Monitor {idx} ({posLabel}{primarySuffix}) — {s.Bounds.Width}×{s.Bounds.Height}",
                IsPrimary = s.Primary,
                IsSelected = idx == selectedMonitorIndex,
                X = s.Bounds.X,
                Y = s.Bounds.Y,
                Width = s.Bounds.Width,
                Height = s.Bounds.Height,
                WorkX = s.WorkingArea.X,
                WorkY = s.WorkingArea.Y,
                WorkWidth = s.WorkingArea.Width,
                WorkHeight = s.WorkingArea.Height
            });
        }
        return result;
    }

    public MonitorInfoDto GetPrimaryMonitor()
    {
        var all = GetMonitors();
        return all.FirstOrDefault(m => m.IsPrimary) ?? all[0];
    }

    public MonitorInfoDto GetMonitorByIndex(int index)
    {
        var all = GetMonitors(index);
        if (index >= 1 && index <= all.Count)
            return all[index - 1];
        return all.FirstOrDefault(m => m.IsPrimary) ?? all[0];
    }

    public int FindMonitorIndexForPoint(int screenX, int screenY)
    {
        var all = GetMonitors();
        foreach (var m in all)
        {
            if (screenX >= m.X && screenX < m.X + m.Width &&
                screenY >= m.Y && screenY < m.Y + m.Height)
            {
                return m.Index;
            }
        }
        return GetPrimaryMonitor().Index;
    }

    public int FindMonitorIndexForRect(int x, int y, int width, int height)
    {
        int cx = x + width / 2;
        int cy = y + height / 2;
        return FindMonitorIndexForPoint(cx, cy);
    }

    public (int ScreenX, int ScreenY) ClampToMonitor(MonitorInfoDto monitor, int screenX, int screenY)
    {
        int clampedX = Math.Clamp(screenX, monitor.X + 1, monitor.X + monitor.Width - 2);
        int clampedY = Math.Clamp(screenY, monitor.Y + 1, monitor.Y + monitor.Height - 2);
        return (clampedX, clampedY);
    }

    public bool IsInsideMonitor(MonitorInfoDto monitor, int screenX, int screenY)
    {
        return screenX >= monitor.X && screenX < monitor.X + monitor.Width &&
               screenY >= monitor.Y && screenY < monitor.Y + monitor.Height;
    }

    private static string DescribePosition(WinForms.Screen screen, List<WinForms.Screen> ordered)
    {
        if (ordered.Count == 1) return "Main";
        int idx = ordered.IndexOf(screen);
        if (ordered.Count == 2) return idx == 0 ? "Left" : "Right";
        if (ordered.Count == 3) return idx switch { 0 => "Left", 1 => "Center", _ => "Right" };
        return $"Display {idx + 1}";
    }
}
