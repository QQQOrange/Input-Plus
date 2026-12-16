using System;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace InputPlus.Core.Settings;

/// <summary>
/// 整数设置项的**宽容读**（Wave G G3）。
///
/// 为什么需要：<c>ScrollOptions</c> 的步长/动画时长这类字段原来是 <c>double</c>，界面上允许
/// 输入小数（<c>137.5</c> 完全可能已经写进用户配置里）。字段改成 <c>int</c> 之后，如果
/// 反序列化直接抛 <see cref="JsonException"/>，<c>SettingsStore</c> 会把整份设置判成"损坏"
/// 并从备份恢复 —— 用户的当次配置全丢。所以旧的小数（数字或字符串形式）一律**吸收**成整数：
/// 四舍五入（远离零），不抛、不丢值。
///
/// 写出一律是整数（<see cref="Utf8JsonWriter.WriteNumberValue(int)"/>）：老版本是 double 字段，
/// 读整数照样能读（int → double 是允许的）→ 回滚版本安全。
/// </summary>
internal static class LenientInt
{
    /// <summary>double → int：四舍五入（远离零）；非有限给 0（只做防御，JSON 数字不会走到）。</summary>
    internal static int FromDouble(double d)
    {
        if (double.IsNaN(d) || double.IsInfinity(d)) return 0;
        double rounded = Math.Round(d, MidpointRounding.AwayFromZero);
        if (rounded <= int.MinValue) return int.MinValue;
        if (rounded >= int.MaxValue) return int.MaxValue;
        return (int)rounded;
    }

    /// <summary>文本 → int：能解析成小数（含 <c>"137.5"</c>）就四舍五入吸收；解析不了返回 false。</summary>
    internal static bool TryFromText(string? text, out int value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (!double.TryParse(text!.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
            return false;
        value = FromDouble(d);
        return true;
    }
}

/// <summary>非可空整数设置项的宽容读（<c>null</c> → 0，随后由 <c>SettingsStore</c> 夹到下限）。</summary>
internal sealed class LenientIntJsonConverter : JsonConverter<int>
{
    public override int Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Number:
                if (reader.TryGetInt32(out int exact)) return exact;
                return LenientInt.FromDouble(reader.GetDouble());
            case JsonTokenType.String:
                string? text = reader.GetString();
                if (LenientInt.TryFromText(text, out int parsed)) return parsed;
                throw new JsonException("这个整数设置项无法解析为数字：\"" + (text ?? "") + "\"");
            case JsonTokenType.Null:
                return 0;
            default:
                throw new JsonException("这个整数设置项的值不是数字（token=" + reader.TokenType + "）");
        }
    }

    public override void Write(Utf8JsonWriter writer, int value, JsonSerializerOptions options)
        => writer.WriteNumberValue(value);
}

/// <summary>可空整数覆盖项的宽容读（<c>null</c> 表示"跟随全局"，保持 null）。</summary>
internal sealed class LenientNullableIntJsonConverter : JsonConverter<int?>
{
    public override int? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return null;
            case JsonTokenType.Number:
                if (reader.TryGetInt32(out int exact)) return exact;
                return LenientInt.FromDouble(reader.GetDouble());
            case JsonTokenType.String:
                string? text = reader.GetString();
                if (LenientInt.TryFromText(text, out int parsed)) return parsed;
                throw new JsonException("这个整数设置项无法解析为数字：\"" + (text ?? "") + "\"");
            default:
                throw new JsonException("这个整数设置项的值不是数字（token=" + reader.TokenType + "）");
        }
    }

    public override void Write(Utf8JsonWriter writer, int? value, JsonSerializerOptions options)
    {
        if (value is { } v) writer.WriteNumberValue(v);
        else writer.WriteNullValue();
    }
}
