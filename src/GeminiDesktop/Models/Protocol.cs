using System.Text.Json;
using System.Text.Json.Serialization;

namespace GeminiDesktop.Models;

public enum SpeedProfile
{
    Standard,
    Hyperdrive
}

public static class IpcProtocol
{
    public const int CurrentSafetyProtocolVersion = 2;
}

public sealed class IpcRequest
{
    [JsonPropertyName("protocolVersion")]
    public int ProtocolVersion { get; set; } = IpcProtocol.CurrentSafetyProtocolVersion;

    [JsonPropertyName("clientId")]
    public string? ClientId { get; set; }

    [JsonPropertyName("requestId")]
    public string? RequestId { get; set; }

    [JsonPropertyName("cancelRequestId")]
    public string? CancelRequestId { get; set; }

    [JsonPropertyName("command")]
    public string Command { get; set; } = string.Empty;

    [JsonPropertyName("timeoutMs")]
    public int? TimeoutMs { get; set; }

    [JsonPropertyName("args")]
    public JsonElement? Args { get; set; }
}

public sealed class IpcResponse
{
    [JsonPropertyName("protocolVersion")]
    public int ProtocolVersion { get; set; } = IpcProtocol.CurrentSafetyProtocolVersion;

    [JsonPropertyName("requestId")]
    public string? RequestId { get; set; }

    [JsonPropertyName("hostInstanceId")]
    public string? HostInstanceId { get; set; }

    [JsonPropertyName("sessionId")]
    public long SessionId { get; set; }

    [JsonPropertyName("knownCompleted")]
    public bool? KnownCompleted { get; set; }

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

    public override string ToString() => Label;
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

    [JsonPropertyName("source")]
    public string Source { get; set; } = "uia"; // "uia" or "ocr"

    [JsonPropertyName("hasFocus")]
    public bool HasFocus { get; set; }

    [JsonPropertyName("isReadOnly")]
    public bool IsReadOnly { get; set; }

    [JsonPropertyName("toggleState")]
    public string? ToggleState { get; set; } // "checked", "unchecked", "indeterminate"

    [JsonPropertyName("isSelected")]
    public bool? IsSelected { get; set; }

    [JsonPropertyName("expandState")]
    public string? ExpandState { get; set; } // "expanded", "collapsed"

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

    [JsonIgnore]
    public long WindowHandle { get; set; }

    [JsonIgnore]
    public string? RuntimeId { get; set; }

    [JsonIgnore]
    public long CaptureSessionId { get; set; }

    [JsonIgnore]
    public long CaptureGeneration { get; set; }

    [JsonIgnore]
    public int MonitorIndex { get; set; }

    // Physical virtual-screen pixel coordinates (for exact Win32 clicking & overlay highlight)
    [JsonIgnore]
    public int ScreenX { get; set; }

    [JsonIgnore]
    public int ScreenY { get; set; }

    [JsonIgnore]
    public int ScreenW { get; set; }

    [JsonIgnore]
    public int ScreenH { get; set; }

    // Preferred clickable point (from UIA ClickablePoint when valid, otherwise center)
    [JsonIgnore]
    public int ClickScreenX { get; set; }

    [JsonIgnore]
    public int ClickScreenY { get; set; }

    [JsonIgnore]
    public int CenterScreenX => ClickScreenX != 0 || ClickScreenY != 0 ? ClickScreenX : ScreenX + ScreenW / 2;

    [JsonIgnore]
    public int CenterScreenY => ClickScreenX != 0 || ClickScreenY != 0 ? ClickScreenY : ScreenY + ScreenH / 2;
}

public sealed class OcrWordInfo
{
    public string Text { get; set; } = string.Empty;
    public int LineIndex { get; set; }
    public int ImageX { get; set; }
    public int ImageY { get; set; }
    public int ImageW { get; set; }
    public int ImageH { get; set; }
    public int ScreenX { get; set; }
    public int ScreenY { get; set; }
    public int ScreenW { get; set; }
    public int ScreenH { get; set; }
    public int CenterImageX => ImageX + ImageW / 2;
    public int CenterImageY => ImageY + ImageH / 2;
    public int CenterScreenX => ScreenX + ScreenW / 2;
    public int CenterScreenY => ScreenY + ScreenH / 2;
}

public sealed class OcrLineInfo
{
    public int LineIndex { get; set; }
    public string Text { get; set; } = string.Empty;
    public int ImageX { get; set; }
    public int ImageY { get; set; }
    public int ImageW { get; set; }
    public int ImageH { get; set; }
    public int ScreenX { get; set; }
    public int ScreenY { get; set; }
    public int ScreenW { get; set; }
    public int ScreenH { get; set; }
    public int CenterImageX => ImageX + ImageW / 2;
    public int CenterImageY => ImageY + ImageH / 2;
    public int CenterScreenX => ScreenX + ScreenW / 2;
    public int CenterScreenY => ScreenY + ScreenH / 2;
    public List<OcrWordInfo> Words { get; set; } = new();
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

    [JsonPropertyName("isElevated")]
    public bool IsElevated { get; set; }

    [JsonPropertyName("x")]
    public int X { get; set; }

    [JsonPropertyName("y")]
    public int Y { get; set; }

    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }

    [JsonIgnore]
    public int ZOrder { get; set; }
}

public enum OcrCompleteness
{
    Complete,
    Partial,
    Failed,
    Unavailable
}

public sealed record OcrRecognitionResult(
    List<OcrLineInfo> Lines,
    OcrCompleteness Completeness,
    string? FailureReason = null)
{
    public bool IsComplete => Completeness == OcrCompleteness.Complete;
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
    public int CropPhysicalWidth { get; set; }
    public int CropPhysicalHeight { get; set; }
    public bool IsCropped => CropOffsetMonitorX != 0 || CropOffsetMonitorY != 0 ||
                             (CropPhysicalWidth > 0 && CropPhysicalWidth < Monitor.Width) ||
                             (CropPhysicalHeight > 0 && CropPhysicalHeight < Monitor.Height);
    public bool GridOverlayDrawn { get; set; }
    public int GridSpacingPx { get; set; } = 100;
    public string CaptureBackend { get; set; } = "GDI";
    public string UiaBackend { get; set; } = "UIA3";
    public long CaptureMs { get; set; }
    public long UiaMs { get; set; }
    public long OcrMs { get; set; }
    public bool OcrRan { get; set; }
    public OcrCompleteness OcrCompleteness { get; set; } = OcrCompleteness.Unavailable;
    public int? LastClickImageX { get; set; }
    public int? LastClickImageY { get; set; }
    public string? ElevatedForegroundWarning { get; set; }
    public string SavedPath { get; set; } = string.Empty;
    public string ImageBase64 { get; set; } = string.Empty;
    public string ImageMimeType { get; set; } = "image/jpeg";
    public List<UiElementInfo> Elements { get; set; } = new();
    public List<OcrLineInfo> OcrLines { get; set; } = new();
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
