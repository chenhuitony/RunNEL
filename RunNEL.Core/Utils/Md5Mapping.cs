using System;
using System.Collections.Generic;
using System.Globalization;

namespace RunNEL.Core.Utils;

public static class Md5Mapping
{
    // 表里的两个值对应网易客户端里两个文件的 MD5：
    //   BootstrapMd5 = 核心库压缩包里那个启动器/加载器 jar（modlauncher-x、loader-x、launchwrapper-x）
    //   DatFileMd5   = 版本包里的 <版本号>.dat
    // 数据来源：x19 核心库接口 CoreLibs_<版本ID>.7z 与客户端包实测核对过，旧条目全部吻合。
    // 表里覆盖网易 PC 端现存的全部版本（2026-12 实测接口 /game-patch-info 依次返回的 21 个版本号，
    // 逐个下载 CoreLibs 包解压后取 <版本>.dat 与 loader/modlauncher/launchwrapper jar 的 MD5）。
    // 1.12 的核心库不带 .dat，无法组成完整 pair，故不收录，仍按 1.12.2 回退。
    private static readonly Dictionary<string, Md5Pair> Mapping = new()
    {
        { "1.7.10",  new Md5Pair("A895FE657915D58F55919CEACD30209D", "538D33D5F35EF01736EDA30F94C61DF6") },
        { "1.8",     new Md5Pair("9BF258C3B0FAF79AEBDF39F0E543873D", "6D2320A3A5031F850C67DBDC1B5A4BAF") },
        { "1.8.8",   new Md5Pair("9BF258C3B0FAF79AEBDF39F0E543873D", "FAB82DFFA597E1D2EF7573860FE89A98") },
        { "1.8.9",   new Md5Pair("A895FE657915D58F55919CEACD30209D", "0CF2074AA7D4B543E35A3D6BB57AF861") },
        { "1.9.4",   new Md5Pair("9BF258C3B0FAF79AEBDF39F0E543873D", "CE5E71E8539725F7A229D5D9CB521952") },
        { "1.10.2",  new Md5Pair("9A4696F840A814A5F865E535D90A20F7", "2DFEC22546ECA8981E81A4ACE85350B9") },
        { "1.11.2",  new Md5Pair("A895FE657915D58F55919CEACD30209D", "20EE71682DE50CA5C84B493478360EDB") },
        { "1.12.2",  new Md5Pair("A895FE657915D58F55919CEACD30209D", "51581ADD89B8AC5A0D8CCDD0E33EE1DE") },
        { "1.13.2",  new Md5Pair("C85E56545C9637EA1FF6D579BE110BBF", "9A5BFF77560C00D8CECFE9612D18CE49") },
        { "1.14.3",  new Md5Pair("28AD53426E2A9587572760542BD085E2", "0C512D6744FE29D8BB5FA9CD7D86A96A") },
        { "1.15",    new Md5Pair("AD3B51BF202CE54B5752554BB8B01F28", "5944D400EBF593213608BC5F63ECCBDB") },
        { "1.16",    new Md5Pair("7B101583C3965371B89A3C9115B27526", "B0712F34B0A584D05D9D29FA68759E29") },
        { "1.18",    new Md5Pair("C3BD2115F23F6FE4B2ADCC7FC4DEFFEA", "56677A2BB31E18246FA241FB02E16D0E") },
        { "1.19.2",  new Md5Pair("71C802C2D9942A59D322AE8CC7EB796F", "BEBFDC70A408AABC9E46BC1D06B3D734") },
        { "1.20",    new Md5Pair("2A7A476411A1687A56DC6848829C1AE4", "D285CBF97D9BA30D3C445DBF1C342634") },
        { "1.20.6",  new Md5Pair("684528BF492A84489F825F5599B3E1C6", "1944F0498671BFC0C9B6E2A2ECEFD48C") },
        { "1.21",    new Md5Pair("684528BF492A84489F825F5599B3E1C6", "574033E7E4841D8AC4C14D7FA5E05337") },
        // 1.21 之后的补丁版本，MD5 各版本不同，必须精确命中，不能拿 1.21 顶替
        { "1.21.8",  new Md5Pair("0940EB12BBCCA745C39AC28C9670DADF", "9B64CC7A53AE3D7FBE6C5C4B223A1CA6") },
        { "1.21.10", new Md5Pair("231D31FCCFFE14773312CFFAD1341F52", "9C6900B74E2ADCC3444FC8DA927D9181") },
        { "1.21.11", new Md5Pair("A27720583FD92E032346BBE07DDDE58C", "AEEA6416F00E6ECDE4B21FAB15882043") },
    };

    public class Md5Pair(string bootstrapMd5, string datFileMd5)
    {
        public string BootstrapMd5 { get; } = bootstrapMd5;
        public string DatFileMd5 { get; } = datFileMd5;
    }

    /// <summary>
    /// 版本名 → 网易的游戏版本 ID（EnumGameVersion 的数值），例如：
    /// 1.21.11 → 1021011、1.20.6 → 1020006、1.7.10 → 1007010。
    /// SDK 自带的枚举只到 1.21，用它拿不到 1.21.8 / 1.21.10 / 1.21.11 这类新版本，
    /// 但接口本身就是按数值走的，所以这里直接算出来再强转枚举即可。
    /// </summary>
    public static int GetVersionCode(string version)
    {
        if (!TryGetVersionCode(version, out var code))
            throw new ArgumentException($"无法解析的游戏版本: {version}");
        return code;
    }

    public static bool TryGetVersionCode(string version, out int code)
    {
        code = 0;
        if (string.IsNullOrWhiteSpace(version)) return false;
        var parts = version.Trim().Split('.');
        if (parts.Length < 2 || parts.Length > 3) return false;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var major)) return false;
        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var minor)) return false;
        var patch = 0;
        if (parts.Length == 3 &&
            !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out patch)) return false;
        // 1.21.11 → 1 * 1000000 + 21 * 1000 + 11
        code = major * 1000000 + minor * 1000 + patch;
        return code > 0;
    }

    /// <summary>
    /// 精确命中优先，其次逐级去掉末段回退（1.21.11 → 1.21.1 → 1.21）。
    /// </summary>
    public static string NormalizeVersion(string version)
    {
        if (string.IsNullOrWhiteSpace(version)) return string.Empty;
        var v = version.Trim();
        while (!Mapping.ContainsKey(v))
        {
            var i = v.LastIndexOf('.');
            if (i <= 0) return version.Trim();
            v = v[..i];
        }
        return v;
    }

    public static Md5Pair GetMd5FromGameVersion(string version)
    {
        var key = NormalizeVersion(version);
        return !Mapping.TryGetValue(key, out var pair)
            ? throw new ArgumentException($"不受支持的游戏版本: {version}")
            : pair;
    }

    public static bool TryGetMd5FromGameVersion(string version, out Md5Pair? pair)
    {
        return Mapping.TryGetValue(NormalizeVersion(version), out pair);
    }

    /// <summary>该版本是否在表里有精确条目（不是回退到主版本）。</summary>
    public static bool HasExactVersion(string version)
    {
        return !string.IsNullOrWhiteSpace(version) && Mapping.ContainsKey(version.Trim());
    }
}
