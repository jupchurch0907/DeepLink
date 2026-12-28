using System.Text.Json;
using System.Text.Json.Serialization;

namespace GeminiDesktop.Models;

public sealed class IpcRequest
{
    [JsonPropertyName("command")]
    public string Command { get; set; } = string.Empty;

    [JsonPropertyName("args")]
    public JsonElement? Args { get; set; }
}

public sealed class IpcResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("abortedByEsc")]
    public bool AbortedByEsc { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("text")]
    public string? Text { get; set; }

    [JsonPropertyName("imageBase64")]
    public string? ImageBase64 { get; set; }

    [JsonPropertyName("imageMimeType")]
    public string? ImageMimeType { get; set; }

    [JsonPropertyName("data")]
    public object? Data { get; set; }
}

public sealed class MonitorInfoDto
{
    [JsonPropertyName("index")]
    public int Index { get; set; } // 1-based user-friendly monitor number

    [JsonPropertyName("deviceName")]
    public string DeviceName { get; set; } = string.Empty;

    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("isPrimary")]
    public bool IsPrimary { get; set; }

    [JsonPropertyName("isSelected")]
    public bool IsSelected { get; set; }

    [JsonPropertyName("x")]
    public int X { get; set; }

    [JsonPropertyName("y")]
    public int Y { get; set; }

    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }

    [JsonPropertyName("workX")]
    public int WorkX { get; set; }

    [JsonPropertyName("workY")]
    public int WorkY { get; set; }

    [JsonPropertyName("workWidth")]
    public int WorkWidth { get; set; }

    [JsonPropertyName("workHeight")]
    public int WorkHeight { get; set; }
}

public sealed class UiElementInfo
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("controlType")]
    public string ControlType { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("value")]
    public string? Value { get; set; }

    [JsonPropertyName("automationId")]
    public string? AutomationId { get; set; }

    // Coordinates in the captured screenshot image space (0..imageWidth, 0..imageHeight)
    [JsonPropertyName("imageX")]
    public int ImageX { get; set; }

    [JsonPropertyName("imageY")]
    public int ImageY { get; set; }

    [JsonPropertyName("imageW")]
    public int ImageW { get; set; }

    [JsonPropertyName("imageH")]
    public int ImageH { get; set; }

    [JsonPropertyName("centerImageX")]
    public int CenterImageX { get; set; }

    [JsonPropertyName("centerImageY")]
    public int CenterImageY { get; set; }

    // Physical virtual-screen pixel coordinates (for exact Win32 clicking & overlay highlight)
    [JsonIgnore]
    public int ScreenX { get; set; }

    [JsonIgnore]
    public int ScreenY { get; set; }

    [JsonIgnore]
    public int ScreenW { get; set; }

    [JsonIgnore]
    public int ScreenH { get; set; }

    [JsonIgnore]
    public int CenterScreenX => ScreenX + ScreenW / 2;

    [JsonIgnore]
    public int CenterScreenY => ScreenY + ScreenH / 2;
}

public sealed class WindowInfoDto
{
    [JsonPropertyName("handle")]
    public long Handle { get; set; }

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("processName")]
    public string ProcessName { get; set; } = string.Empty;

    [JsonPropertyName("processId")]
    public int ProcessId { get; set; }

    [JsonPropertyName("monitorIndex")]
    public int MonitorIndex { get; set; }

    [JsonPropertyName("isForeground")]
    public bool IsForeground { get; set; }

    [JsonPropertyName("isMinimized")]
    public bool IsMinimized { get; set; }

    [JsonPropertyName("isMaximized")]
    public bool IsMaximized { get; set; }

    [JsonPropertyName("x")]
    public int X { get; set; }

    [JsonPropertyName("y")]
    public int Y { get; set; }

    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }
}

public sealed class ScreenCaptureResult
{
    public MonitorInfoDto Monitor { get; set; } = new();
    public int ImageWidth { get; set; }
    public int ImageHeight { get; set; }
    public double ScaleX { get; set; } = 1.0; // physical pixels per image pixel
    public double ScaleY { get; set; } = 1.0;
    public int CropOffsetMonitorX { get; set; } // physical monitor-relative crop offset
    public int CropOffsetMonitorY { get; set; }
    public bool GridOverlayDrawn { get; set; }
    public string SavedPath { get; set; } = string.Empty;
    public string ImageBase64 { get; set; } = string.Empty;
    public string ImageMimeType { get; set; } = "image/jpeg";
    public List<UiElementInfo> Elements { get; set; } = new();
    public List<WindowInfoDto> Windows { get; set; } = new();
    public WindowInfoDto? ForegroundWindow { get; set; }
}

public enum SessionState
{
    Idle,
    Active,
    PausedForUser,
    AbortedByEsc
}

public sealed class ActionLogEntry
{
    public DateTime Timestamp { get; set; } = DateTime.Now;
    public string Category { get; set; } = "INFO";
    public string Summary { get; set; } = string.Empty;
    public string TimeText => Timestamp.ToString("HH:mm:ss");
}
