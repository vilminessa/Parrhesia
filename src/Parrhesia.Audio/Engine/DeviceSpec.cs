namespace Parrhesia.Audio.Engine;

/// <summary>
/// Разбор DeviceId узла графа. Форматы:
/// "default:capture" / "default:render" — устройство по умолчанию;
/// "loopback:default" / "loopback:&lt;MMDeviceId&gt;" — захват того, что играет на устройстве вывода;
/// "virtual:parrhesia" — виртуальный вывод Parrhesia (драйвер \\.\ParrhesiaFeed);
/// "&lt;MMDeviceId&gt;" — конкретный endpoint.
/// </summary>
public readonly record struct DeviceSpec(bool Loopback, DeviceSpecTarget Target, string DeviceId)
{
    public const string DefaultCapture = "default:capture";
    public const string DefaultRender = "default:render";
    public const string DefaultLoopback = "loopback:default";
    public const string VirtualParrhesia = "virtual:parrhesia";

    /// <summary>DeviceSpec-id виртуального endpoint'а лана (1 — канонический "virtual:parrhesia").</summary>
    public static string VirtualForLane(int lane) =>
        lane <= 1 ? VirtualParrhesia : $"{VirtualParrhesia}:{lane}";

    /// <summary>
    /// Номер лана виртуального endpoint'а (1 для "virtual:parrhesia",
    /// N для "virtual:parrhesia:N"; прочие цели не лановые).
    /// </summary>
    public int VirtualLane =>
        Target == DeviceSpecTarget.Virtual && int.TryParse(DeviceId, out var lane) ? lane : 1;

    public static bool TryParse(string? deviceId, out DeviceSpec spec)
    {
        spec = default;
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return false;
        }

        if (deviceId == DefaultCapture)
        {
            spec = new DeviceSpec(false, DeviceSpecTarget.DefaultCapture, string.Empty);
            return true;
        }

        if (deviceId == DefaultRender)
        {
            spec = new DeviceSpec(false, DeviceSpecTarget.DefaultRender, string.Empty);
            return true;
        }

        if (deviceId == DefaultLoopback)
        {
            spec = new DeviceSpec(true, DeviceSpecTarget.DefaultRender, string.Empty);
            return true;
        }

        if (deviceId == VirtualParrhesia)
        {
            spec = new DeviceSpec(false, DeviceSpecTarget.Virtual, string.Empty);
            return true;
        }

        // Виртуальный endpoint конкретного лана: "virtual:parrhesia:N"
        // (N в пределах установленных кабелей; 1 канонизируется в базовый формат).
        if (deviceId.StartsWith(VirtualParrhesia + ":", StringComparison.Ordinal))
        {
            var laneText = deviceId[(VirtualParrhesia.Length + 1)..];
            if (!int.TryParse(laneText, out var lane) ||
                lane < 1 ||
                lane > Parrhesia.Audio.Devices.CablePlanner.MaxCables)
            {
                return false;
            }

            spec = new DeviceSpec(
                false,
                DeviceSpecTarget.Virtual,
                lane == 1 ? string.Empty : lane.ToString());
            return true;
        }

        if (deviceId.StartsWith("loopback:", StringComparison.Ordinal))
        {
            var id = deviceId["loopback:".Length..];
            if (id.Length == 0)
            {
                return false;
            }

            spec = new DeviceSpec(true, DeviceSpecTarget.ById, id);
            return true;
        }

        spec = new DeviceSpec(false, DeviceSpecTarget.ById, deviceId);
        return true;
    }

    public override string ToString() => this switch
    {
        { Loopback: true, Target: DeviceSpecTarget.DefaultRender } => "loopback:default",
        { Loopback: true, Target: DeviceSpecTarget.ById } => "loopback:" + DeviceId,
        { Target: DeviceSpecTarget.DefaultCapture } => "default:capture",
        { Target: DeviceSpecTarget.DefaultRender } => "default:render",
        { Target: DeviceSpecTarget.Virtual } when DeviceId.Length == 0 => VirtualParrhesia,
        { Target: DeviceSpecTarget.Virtual } => VirtualParrhesia + ":" + DeviceId,
        _ => DeviceId,
    };
}

public enum DeviceSpecTarget
{
    DefaultCapture,
    DefaultRender,
    ById,
    Virtual,
}
