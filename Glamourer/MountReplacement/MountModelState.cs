using System.Text.Json;
using Glamourer.Designs;
using Luna;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ModelType = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase.ModelType;

namespace Glamourer.MountReplacement;

internal readonly record struct MountModelState(uint SourceMountId, uint TargetMountId, uint ModelCharaId)
{
    private const string Property = "MountModel";

    public void WriteTo(JObject design)
        => design[Property] = new JObject
        {
            [nameof(SourceMountId)] = SourceMountId,
            [nameof(TargetMountId)] = TargetMountId,
            [nameof(ModelCharaId)] = ModelCharaId,
        };

    public static string Encode(JObject design)
        => Encoding.ASCII.GetString(DesignConverter.ToBase64(Encoding.UTF8.GetBytes(design.ToString(Formatting.None))));

    // Null indicates a present but invalid field. An ordinary Glamourer payload has no mount override.
    public static bool TryRead(object input, out MountModelState? state)
    {
        state = null;
        JsonElement json;
        try
        {
            switch (input)
            {
                case string text when CompressionFunctions.Decode(text, out var compressed)
                    && !compressed.IsEmpty && compressed.Span[0] == DesignConverter.Version:
                    if (CompressionFunctions.Decompress(compressed, CompressionVersionMode.Uncompressed, out Memory<byte> data)
                        != DesignConverter.Version)
                        return false;

                    json = JsonElement.Parse(data.Span);
                    break;
                case JObject obj:
                    json = obj.ToElement();
                    break;
                case JsonElement element:
                    json = element;
                    break;
                default:
                    return false;
            }
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidDataException or IOException)
        {
            return false;
        }

        if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty(Property, out var mount))
            return false;

        if (mount.ValueKind == JsonValueKind.Object
         && ReadId(mount, nameof(SourceMountId), out var source)
         && ReadId(mount, nameof(TargetMountId), out var target)
         && ReadId(mount, nameof(ModelCharaId), out var modelChara))
            state = new MountModelState(source, target, modelChara);

        return true;

        static bool ReadId(JsonElement json, string property, out uint id)
        {
            id = 0;
            return json.TryGetProperty(property, out var number) && number.ValueKind == JsonValueKind.Number
                && number.TryGetUInt32(out id) && id != 0;
        }
    }

    public static string? CompatibilityIssue(MountInfo source, MountInfo target)
    {
        var sourceType = (ModelType)source.ModelType;
        var targetType = (ModelType)target.ModelType;
        if (sourceType is not (ModelType.Monster or ModelType.DemiHuman)
         || targetType is not (ModelType.Monster or ModelType.DemiHuman))
            return "这只坐骑的模型类型不能同步。";

        if (source.Id == 1 || target.Id == 1)
            return "军用陆行鸟使用角色专属的鸟甲和羽色，不能使用模型 ID 同步。";

        if (source.ExtraSeats != target.ExtraSeats || source.IsFlying != target.IsFlying)
            return "此组合的座位数或飞行能力不同。";

        if (target.ModelChara == 0)
            return "找不到目标坐骑的 ModelChara 编号。";

        return null;
    }

    internal static bool ShowAsTarget(IReadOnlyDictionary<uint, MountInfo> mounts, uint sourceId, uint targetId)
    {
        if (targetId is 0 || sourceId is 0)
            return true;

        if (sourceId == targetId)
            return false;

        return !mounts.TryGetValue(sourceId, out var source)
         || !mounts.TryGetValue(targetId, out var target)
         || CompatibilityIssue(source, target) == null;
    }

    public bool TryResolve(IReadOnlyDictionary<uint, MountInfo> mounts, [NotNullWhen(true)] out MountInfo? source,
        [NotNullWhen(true)] out MountInfo? target)
    {
        target = null;
        return mounts.TryGetValue(SourceMountId, out source)
            && mounts.TryGetValue(TargetMountId, out target)
            && target.ModelChara == ModelCharaId
            && CompatibilityIssue(source, target) == null;
    }
}

internal readonly record struct MountSyncGroup(byte ExtraSeats, bool IsFlying)
{
    public static MountSyncGroup From(MountInfo mount)
        => new(mount.ExtraSeats, mount.IsFlying);

    public static string TypeLabel(MountInfo mount)
        => (ModelType)mount.ModelType switch
        {
            ModelType.Monster   => "怪物",
            ModelType.DemiHuman => "亚人",
            _                   => "无法同步",
        };

    public string? Title()
    {
        if (ExtraSeats == 0 && IsFlying)
            return null;

        var seats = ExtraSeats switch
        {
            0 => null,
            1 => "双人",
            _ => $"{ExtraSeats + 1} 人",
        };
        if (IsFlying)
            return seats;

        return seats is null ? "地面" : $"{seats} · 地面";
    }
}
