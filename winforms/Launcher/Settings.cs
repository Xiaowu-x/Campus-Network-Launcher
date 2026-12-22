using System.Security.Cryptography;
using System.Text;
using YamlDotNet.RepresentationModel;
using YamlDotNet.Core;

namespace Campus;

internal static class YamlLookup
{
    public static YamlNode? GetValueOrDefault(this IDictionary<YamlNode, YamlNode> map, string key) =>
        map.TryGetValue(key, out var value) ? value : null;
}

internal sealed class Settings
{
    public readonly string FileName;
    private YamlMappingNode root = new();
    private byte[]? original;
    // 只读诊断不加载用户配置。
    internal Settings() { FileName = ""; }
    public Settings(string file)
    {
        FileName = Path.GetFullPath(file);
        if (!File.Exists(FileName))
        {
            Put("main", "version", "3");
            Put("auto", "enabled", "true");
            return;
        }
        original = File.ReadAllBytes(FileName);
        var yaml = new YamlStream();
        using var input = new StreamReader(new MemoryStream(original));
        yaml.Load(input);
        root = yaml.Documents.Single().RootNode as YamlMappingNode ?? throw new InvalidDataException("配置格式错误");
        if (Get("main", "version") != "3") throw new InvalidDataException("仅支持第 3 版配置，原文件未修改。");
    }

    public YamlNode? Node(string section, string key) =>
        (root.Children.GetValueOrDefault(section) as YamlMappingNode)?.Children.GetValueOrDefault(key);
    public string Get(string section, string key, string fallback = "") =>
        (Node(section, key) as YamlScalarNode)?.Value ?? fallback;
    public bool Flag(string section, string key, bool fallback = false) =>
        Get(section, key, fallback.ToString()).ToLowerInvariant() is "1" or "true" or "yes" or "on";
    public int Number(string section, string key, int fallback, int min = 1) =>
        int.TryParse(Get(section, key), out int n) && n >= min && n <= 86400 ? n : fallback;
    public string[] List(string section, string key, params string[] defaults) =>
        Node(section, key) is YamlSequenceNode seq ? seq.Children.OfType<YamlScalarNode>()
            .Select(n => n.Value?.Trim() ?? "").Where(s => s.Length > 0).ToArray() : defaults;
    public Dictionary<string, string> Fields(string section) =>
        root.Children.GetValueOrDefault(section) is YamlMappingNode map ?
            map.Children.ToDictionary(p => p.Key.ToString(), p => ((YamlScalarNode)p.Value).Value ?? "") : new();

    public string Cookie => (root.Children.GetValueOrDefault("cookie") as YamlScalarNode)?.Value ?? "";
    public bool Auto => Flag("auto", "enabled");
    public string User => Auto && Get("auto", "user_id") != "" ? Get("auto", "user_id") : Get("login_data", "userId");
    public string Server => Get("url", "server").TrimEnd('/');
    public string Service => Get("auto", "service");
    public string Wifi => Get("wifi", "ssid");
    public bool Repair => Flag("ipfix", "enabled");
    public string[] Dns => List("ipfix", "backup_dns", "223.5.5.5", "1.1.1.1");
    public string[] Services => List("auto", "service_options", "教师免费", "学生免费", "中国电信", "中国移动", "中国联通");
    public bool NeedsSetup => User.Trim() is "" or "00000000000" ||
        (Auto ? Password == "" : Server == "" || Get("login_data", "password") == "");
    public string Password
    {
        get
        {
            var token = Get("auto", "password");
            if (!token.StartsWith("dpapi:", StringComparison.Ordinal)) return token;
            try
            {
                var bytes = ProtectedData.Unprotect(Convert.FromBase64String(token[6..]), null, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(bytes);
            }
            catch (Exception e) when (e is CryptographicException or FormatException) { return ""; }
        }
    }
    public void SetPassword(string password)
    {
        var data = ProtectedData.Protect(Encoding.UTF8.GetBytes(password), null, DataProtectionScope.CurrentUser);
        Put("auto", "password", "dpapi:" + Convert.ToBase64String(data));
    }

    private YamlMappingNode Section(string name)
    {
        if (!root.Children.TryGetValue(name, out var node)) root.Children[name] = node = new YamlMappingNode();
        return node as YamlMappingNode ?? throw new InvalidDataException($"配置段 {name} 不是映射。");
    }
    public void Put(string section, string key, string value) =>
        Section(section).Children[key] = new YamlScalarNode(value)
        {
            Style = key is "enabled" or "version" or "suppress_portal_popup" ? ScalarStyle.Plain : ScalarStyle.SingleQuoted
        };
    public void PutServices(IEnumerable<string> names) =>
        Section("auto").Children["service_options"] = new YamlSequenceNode(names.Select(s => new YamlScalarNode(s) { Style = ScalarStyle.SingleQuoted }));

    // 先写副本并重新解析，再以同卷原子替换提交。配置被外部改动时不覆盖。
    public void Edit(Action<Settings> change)
    {
        var copy = new Settings(FileName);
        if (!(original ?? []).SequenceEqual(copy.original ?? []))
            throw new IOException("配置已在外部修改，请重启后再试。");
        change(copy);
        var secret = copy.Get("auto", "password");
        if (secret.Length > 0 && !secret.StartsWith("dpapi:", StringComparison.Ordinal)) copy.SetPassword(secret);
        var dir = Path.GetDirectoryName(FileName)!;
        Directory.CreateDirectory(dir);
        var tmp = FileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new StreamWriter(tmp, false, new UTF8Encoding(false)))
                new YamlStream(new YamlDocument(copy.root)).Save(output, false);
            var verified = new Settings(tmp);
            if (original != null)
            {
                if (!File.ReadAllBytes(FileName).SequenceEqual(original)) throw new IOException("配置已修改，取消写入。");
                var backup = Directory.CreateDirectory(Path.Combine(dir, "backups"));
                File.Replace(tmp, FileName, Path.Combine(backup.FullName, $"{Path.GetFileName(FileName)}.{DateTime.Now:yyyyMMddHHmmssfff}.{Guid.NewGuid():N}.bak"));
            }
            else File.Move(tmp, FileName);
            original = verified.original;
            root = verified.root;
        }
        finally { File.Delete(tmp); }
    }
}
