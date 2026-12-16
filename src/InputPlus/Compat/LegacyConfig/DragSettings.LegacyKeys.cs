using System.Text.Json.Serialization;

namespace InputPlus.Core.HoldDrag;

/// <summary>
/// 旧版按住拖拽配置（<c>HoldDragJson</c>）的旧键名兼容层。
/// 每个属性只有 setter：反序列化时把旧键的值落到 <see cref="DragSettings"/> 的新属性上，
/// 保存时只写新键、不会写回旧键。全仓只有这一处知道旧键拼写；
/// 兼容周期（2 个大版本）结束后整文件删除。
/// </summary>
internal sealed partial class DragSettings
{
    [JsonPropertyName("TriggerKey")] public string OldTriggerKey { set => TriggerChord = value; }
    [JsonPropertyName("SwallowTrigger")] public bool OldSwallowTrigger { set => ConsumeTrigger = value; }
    [JsonPropertyName("TriggerHoldMs")] public int OldTriggerHoldMs { set => HoldDelayMs = value; }
    [JsonPropertyName("Device")] public string OldDevice { set => DeviceScope = value; }
    [JsonPropertyName("ActionLeft")] public string OldActionLeft { set => LeftButtonAction = value; }
    [JsonPropertyName("ActionMiddle")] public string OldActionMiddle { set => MiddleButtonAction = value; }
    [JsonPropertyName("ActionRight")] public string OldActionRight { set => RightButtonAction = value; }
    [JsonPropertyName("ActionX1")] public string OldActionX1 { set => Side1Action = value; }
    [JsonPropertyName("ActionX2")] public string OldActionX2 { set => Side2Action = value; }

    [JsonPropertyName("AeroSnap")] public bool OldAeroSnap { set => SnapEnabled = value; }
    [JsonPropertyName("AutoSnap")] public int OldAutoSnap { set => SnapMode = value; }
    [JsonPropertyName("SnapThreshold")] public int OldSnapThreshold { set => SnapEdgePx = value; }
    [JsonPropertyName("SnapGap")] public int OldSnapGap { set => SnapGapPx = value; }
    [JsonPropertyName("ProcessBlacklist")] public string OldProcessBlacklist { set => ExcludedProcesses = value; }
    [JsonPropertyName("WindowBlacklist")] public string OldWindowBlacklist { set => ExcludedWindows = value; }
    [JsonPropertyName("SnapList")] public string OldSnapList { set => CaptionlessWindows = value; }

    [JsonPropertyName("MoveTrans")] public int OldMoveTrans { set => MoveOpacity = value; }
    [JsonPropertyName("MoveRate")] public int OldMoveRate { set => MovePixelsPerTick = value; }
    [JsonPropertyName("ResizeRate")] public int OldResizeRate { set => ResizePixelsPerTick = value; }
    [JsonPropertyName("WheelResize")] public bool OldWheelResize { set => WheelResizes = value; }
    [JsonPropertyName("ZoomFrac")] public int OldZoomFrac { set => ZoomDivisor = value; }
    [JsonPropertyName("ZoomFracShift")] public int OldZoomFracShift { set => FastZoomDivisor = value; }
    [JsonPropertyName("RefreshRate")] public int OldRefreshRate { set => FrameIntervalMs = value; }
    [JsonPropertyName("DragThreshold")] public int OldDragThreshold { set => DragStartThreshold = value; }
    [JsonPropertyName("DragOutThresholdPx")] public int OldDragOutThresholdPx { set => DragOutPx = value; }
    [JsonPropertyName("RezTimer")] public int OldRezTimer { set => ResizeTimerMode = value; }
    [JsonPropertyName("AutoRemaximize")] public int OldAutoRemaximize { set => RestoreMaximizeMode = value; }
    [JsonPropertyName("AutoFocus")] public bool OldAutoFocus { set => AutoFocusOnDrag = value; }
    [JsonPropertyName("AsyncWindowPos")] public bool OldAsyncWindowPos { set => AsyncWindowMove = value; }
    [JsonPropertyName("KickBack")] public bool OldKickBack { set => SnapRebound = value; }
    [JsonPropertyName("RateDefaultsVersion")] public int OldRateDefaultsVersion { set => DefaultsRevision = value; }

    [JsonPropertyName("CenterFraction")] public int OldCenterFraction { set => CenterBandPct = value; }
    [JsonPropertyName("SidesFraction")] public int OldSidesFraction { set => SideBandScale = value; }
    [JsonPropertyName("ResizeCenter")] public int OldResizeCenter { set => CenterResizeMode = value; }
    [JsonPropertyName("ResizeBothAxes")] public bool OldResizeBothAxes { set => DualAxisResize = value; }
    [JsonPropertyName("ResizeAxesThreshold")] public int OldResizeAxesThreshold { set => AxisAdoptPx = value; }
}
