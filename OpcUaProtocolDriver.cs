using IntelliData.Solutions.Protocols.Abstractions;
using Opc.Ua;
using Opc.Ua.Client;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json;

namespace IntelliData.Solutions.OPCUA;

/// <summary>
/// OPC UA implementation of <see cref="IProtocolDriver"/> using the existing client manager/data access helpers.
/// </summary>
public sealed class OpcUaProtocolDriver : IProtocolDriver, IBulkProtocolDriver
{
    private readonly OpcUaCredentialCache _credentialCache = new();
    private Options _options = new();
    private string? _endpointUrl;

    public string Key => "opcua";

    public bool IsConnected => OPCUAClientManager.Instance.IsConnected();

    public Task ConfigureAsync(Dictionary<string, object> settings, CancellationToken ct = default)
    {
        if (settings is null)
            throw new ArgumentNullException(nameof(settings));

        _endpointUrl = TryGetString(settings, "EndpointUrl", "Endpoint", "Url", "ServerUrl")
                       ?? _endpointUrl;
        if (string.IsNullOrWhiteSpace(_endpointUrl))
        {
            throw new InvalidOperationException("OPC UA endpoint is not configured. Provide Plc.EndpointUrl (or Endpoint/Url).");
        }

        var optionsDict = TryGetDictionary(settings, "Options") ?? settings;
        _options = BuildOptions(optionsDict, _options);

        _credentialCache.Configure(settings);

        return Task.CompletedTask;
    }

    /// <summary>从 settings 字典构造强类型连接选项（缺省回落到 defaults）。</summary>
    private static Options BuildOptions(Dictionary<string, object> src, Options defaults) => new()
    {
        ApplicationName = TryGetString(src, "ApplicationName") ?? defaults.ApplicationName,
        UseSecurity = TryGetBool(src, "UseSecurity", defaults.UseSecurity),
        AutoAcceptUntrustedCertificates = TryGetBool(src, "AutoAcceptUntrustedCertificates", defaults.AutoAcceptUntrustedCertificates),
        CheckDomain = TryGetBool(src, "CheckDomain", defaults.CheckDomain),
        AppCertStoreType = TryGetString(src, "AppCertStoreType") ?? defaults.AppCertStoreType,
        AppCertStorePath = TryGetString(src, "AppCertStorePath") ?? defaults.AppCertStorePath,
        TrustedStoreType = TryGetString(src, "TrustedStoreType") ?? defaults.TrustedStoreType,
        TrustedStorePath = TryGetString(src, "TrustedStorePath") ?? defaults.TrustedStorePath,
        SessionTimeoutMs = (uint)TryGetInt(src, "SessionTimeoutMs", (int)defaults.SessionTimeoutMs),
        OperationTimeoutMs = TryGetInt(src, "OperationTimeoutMs", defaults.OperationTimeoutMs),
        KeepAliveIntervalMs = TryGetInt(src, "KeepAliveIntervalMs", defaults.KeepAliveIntervalMs),
        ReconnectPeriodMs = TryGetInt(src, "ReconnectPeriodMs", defaults.ReconnectPeriodMs),
        SecurityPolicyUri = TryGetString(src, "SecurityPolicyUri") ?? defaults.SecurityPolicyUri,
        MessageSecurityMode = TryGetEnum<MessageSecurityMode>(src, "MessageSecurityMode") ?? defaults.MessageSecurityMode
    };

    public async Task<bool> EnsureConnectedAsync(CancellationToken ct = default)
    {
        if (IsConnected)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(_endpointUrl))
            throw new InvalidOperationException("OPC UA endpoint not configured. Call ConfigureAsync first.");

        var identity = _credentialCache.CreateIdentity();
        var ok = await OPCUAClientManager.Instance.ConnectAsync(_endpointUrl, identity, _options, ct).ConfigureAwait(false);
        if (!ok)
        {
            // Attempt to fall back to anonymous if credentials failed.
            if (_credentialCache.HasCredentials && !_credentialCache.IsAnonymousOnly)
            {
                var fallback = _credentialCache.CreateAnonymous();
                ok = await OPCUAClientManager.Instance.ConnectAsync(_endpointUrl, fallback, _options, ct).ConfigureAwait(false);
            }
        }

        return ok;
    }

    public Task DisconnectAsync(CancellationToken ct = default)
    {
        return OPCUAClientManager.Instance.DisconnectAsync(ct);
    }

    public async Task<object?> ReadAsync(TagDescriptor tag, CancellationToken ct = default)
    {
        var nodeId = ResolveNodeId(tag);
        var value = await OPCUADataAccess.ReadValueAsync<object>(nodeId, ct).ConfigureAwait(false);
        return ConvertValue(value, tag.Type);
    }

    public async Task<IDictionary<string, object?>> ReadManyAsync(IEnumerable<TagDescriptor> tags, CancellationToken ct = default)
    {
        var tagList = tags.ToList();
        if (tagList.Count == 0) return new Dictionary<string, object?>();

        var nodeIds = tagList.Select(ResolveNodeId).ToArray();
        var raw = await OPCUADataAccess.ReadManyAsync(nodeIds, ct).ConfigureAwait(false);

        var dict = new Dictionary<string, object?>(tagList.Count, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < tagList.Count; i++)
        {
            var tag = tagList[i];
            var nodeId = nodeIds[i];
            if (raw.TryGetValue(nodeId, out var dv))
            {
                dict[tag.Name ?? nodeId] = ConvertValue(dv?.Value, tag.Type);
            }
        }
        return dict;
    }

    public async Task WriteBoolAsync(Dictionary<string, object> address, bool value, CancellationToken ct = default)
    {
        var nodeId = ResolveNodeId(address, fallback: null) ??
                     throw new ArgumentException("OPC UA write requires NodeId in address.", nameof(address));

        var status = await OPCUADataAccess.WriteValueAsync(nodeId, value, ct).ConfigureAwait(false);
        if (StatusCode.IsBad(status))
        {
            throw new InvalidOperationException($"OPC UA write failed: {status}");
        }
    }

    public async Task PulseAsync(Dictionary<string, object> address, int pulseMs, CancellationToken ct = default)
    {
        await WriteBoolAsync(address, true, ct).ConfigureAwait(false);
        try
        {
            await Task.Delay(Math.Max(20, pulseMs), ct).ConfigureAwait(false);
        }
        catch (TaskCanceledException)
        {
            // ignore cancellation during pulse delay; ensure we still attempt to reset below.
        }
        await WriteBoolAsync(address, false, ct).ConfigureAwait(false);
    }

    private static object? ConvertValue(object? value, string? type)
    {
        if (value is null || string.IsNullOrWhiteSpace(type))
        {
            return value;
        }

        var normalized = type.Trim().ToUpperInvariant();
        try
        {
            return normalized switch
            {
                "BOOL" or "BOOLEAN" => Convert.ToBoolean(value, CultureInfo.InvariantCulture),
                "INT" or "DINT" or "INT16" or "INT32" => Convert.ToInt32(value, CultureInfo.InvariantCulture),
                "UINT" or "UINT16" or "UINT32" => Convert.ToUInt32(value, CultureInfo.InvariantCulture),
                "REAL" or "FLOAT" => Convert.ToDouble(value, CultureInfo.InvariantCulture),
                "DOUBLE" => Convert.ToDouble(value, CultureInfo.InvariantCulture),
                "STRING" or "WSTRING" => Convert.ToString(value, CultureInfo.InvariantCulture),
                _ => value
            };
        }
        catch
        {
            return value;
        }
    }

    private static string ResolveNodeId(TagDescriptor tag)
    {
        // 这里做一次“大小写无关”的字典归一化，避免外部传入 case-sensitive 字典导致取不到 key
        var address = tag.Address is null
            ? new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, object>(tag.Address, StringComparer.OrdinalIgnoreCase);

        return ResolveNodeId(address, tag.Name)
               ?? throw new ArgumentException("Tag must specify NodeId in address or use Name as NodeId.");
    }

    private static string? ResolveNodeId(Dictionary<string, object> address, string? fallback)
    {
        // 1) 先拿 raw（允许 NodeId/Id/Node/Path，兼容老配置）
        var raw = TryGetString(address, "NodeId", "Id", "Node", "Path")
                  ?? (!string.IsNullOrWhiteSpace(fallback) ? fallback!.Trim() : null);

        if (string.IsNullOrWhiteSpace(raw))
            return null;

        raw = raw.Trim();

        // 2) 如果已经是标准形式（含 ns= 或 nsu=），直接返回
        // 常见：ns=2;s=xxx  或 ns=2;i=123  或 nsu=urn:xxx;s=yyy
        if (raw.StartsWith("ns=", StringComparison.OrdinalIgnoreCase) ||
            raw.StartsWith("nsu=", StringComparison.OrdinalIgnoreCase))
        {
            return raw;
        }

        // 3) 尝试解析 NamespaceIndex / NamespaceUri
        // 优先 NamespaceUri（更稳），其次 NamespaceIndex
        ushort? nsIndex = null;

        // 3.1 先从 address 里取 NamespaceIndex（可能是 ushort/int/long/JsonElement/string）
        if (TryGetUShort(address, out var idx, "NamespaceIndex", "NsIndex", "nsIndex"))
            nsIndex = idx;

        // 3.2 如果没有 index，再尝试用 NamespaceUri 反查
        if (!nsIndex.HasValue)
        {
            var nsUri = TryGetString(address, "NamespaceUri", "NsUri", "nsUri");
            nsIndex = TryResolveNamespaceIndex(nsUri);
        }

        // 4) 补全规则：
        // - raw 如果是 i=/s=/g=/b= 形式，缺少 ns= 时就补 ns=xx;
        // - raw 如果只是普通字符串（例如 "Line/A"），当做 string identifier：ns=xx;s=Line/A
        if (LooksLikeNodeIdIdentifier(raw))
        {
            if (nsIndex.HasValue)
                return $"ns={nsIndex.Value};{raw}";

            // 如果你希望“严格要求必须提供 ns 信息”，这里可以改为 throw
            // 但为了兼容现场已有配置，给一个保守兜底：默认 ns=0
            return $"ns=0;{raw}";
        }

        // raw 是普通字符串：按 string identifier 处理
        if (nsIndex.HasValue)
        {
            var node = new NodeId(raw, nsIndex.Value);
            return node.ToString(); // 通常输出 ns=x;s=raw
        }

        // 同样兜底 ns=0
        return new NodeId(raw, 0).ToString();
    }

    private static bool LooksLikeNodeIdIdentifier(string raw)
    {
        // NodeId identifier 的常见格式：i= / s= / g= / b=
        // 例如：i=2258  s=Line/A
        return raw.StartsWith("i=", StringComparison.OrdinalIgnoreCase) ||
               raw.StartsWith("s=", StringComparison.OrdinalIgnoreCase) ||
               raw.StartsWith("g=", StringComparison.OrdinalIgnoreCase) ||
               raw.StartsWith("b=", StringComparison.OrdinalIgnoreCase);
    }
    private static ushort? TryResolveNamespaceIndex(string? namespaceUri)
    {
        if (string.IsNullOrWhiteSpace(namespaceUri))
            return null;

        try
        {
            // 这里尽量不改你现有 OPCUAClientManager 的公共 API，
            // 用反射尝试拿到 Session，再用 NamespaceUris.GetIndex(uri) 求 index。
            var mgr = OPCUAClientManager.Instance;
            var sessionProp = mgr.GetType().GetProperty("Session", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            var sessionObj = sessionProp?.GetValue(mgr);

            if (sessionObj is Session session)
            {
                // OPC UA .NET Standard 的 NamespaceTable 通常提供 GetIndex(string)
                // 如果你的版本没有 GetIndex，则下面 catch 会兜底返回 null
                var nsTable = session.NamespaceUris;
                var idx = nsTable.GetIndex(namespaceUri);
                if (idx >= 0) return (ushort)idx;
            }
        }
        catch
        {
            // ignore and return null
        }

        return null;
    }

    private static bool TryGetUShort(Dictionary<string, object> source, out ushort value, params string[] keys)
    {
        value = 0;

        foreach (var key in keys)
        {
            if (!source.TryGetValue(key, out var raw) || raw is null)
                continue;

            // 直接类型
            if (raw is ushort us) { value = us; return true; }
            if (raw is short s && s >= 0) { value = (ushort)s; return true; }
            if (raw is int i && i >= 0 && i <= ushort.MaxValue) { value = (ushort)i; return true; }
            if (raw is long l && l >= 0 && l <= ushort.MaxValue) { value = (ushort)l; return true; }

            // JsonElement
            if (raw is JsonElement je)
            {
                if (je.ValueKind == JsonValueKind.Number && je.TryGetInt32(out var ji) && ji >= 0 && ji <= ushort.MaxValue)
                {
                    value = (ushort)ji;
                    return true;
                }
                if (je.ValueKind == JsonValueKind.String && ushort.TryParse(je.GetString(), out var parsed))
                {
                    value = parsed;
                    return true;
                }
            }

            // string
            if (raw is string str && ushort.TryParse(str.Trim(), out var parsedStr))
            {
                value = parsedStr;
                return true;
            }
        }

        return false;
    }

    private static string? TryGetString(Dictionary<string, object> source, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (source.TryGetValue(key, out var raw) && raw is not null)
            {
                if (raw is string s)
                {
                    var trimmed = s.Trim();
                    if (trimmed.Length > 0)
                        return trimmed;
                }
                else if (raw is JsonElement je)
                {
                    if (je.ValueKind == JsonValueKind.String)
                    {
                        var trimmed = je.GetString()?.Trim();
                        if (!string.IsNullOrEmpty(trimmed))
                            return trimmed;
                    }
                }
                else
                {
                    var str = raw.ToString()?.Trim();
                    if (!string.IsNullOrEmpty(str))
                        return str;
                }
            }
        }

        return null;
    }

    private static bool TryGetBool(Dictionary<string, object> source, string key, bool defaultValue)
    {
        if (!source.TryGetValue(key, out var raw) || raw is null)
            return defaultValue;

        if (raw is bool b) return b;
        if (raw is JsonElement je)
        {
            if (je.ValueKind == JsonValueKind.True) return true;
            if (je.ValueKind == JsonValueKind.False) return false;
            if (je.ValueKind == JsonValueKind.String && bool.TryParse(je.GetString(), out var parsed)) return parsed;
        }

        if (raw is string s)
        {
            if (bool.TryParse(s, out var parsed)) return parsed;
            if (int.TryParse(s, out var i)) return i != 0;
        }

        if (raw is int i2) return i2 != 0;
        if (raw is long l) return l != 0;

        return defaultValue;
    }

    private static int TryGetInt(Dictionary<string, object> source, string key, int defaultValue)
    {
        if (!source.TryGetValue(key, out var raw) || raw is null)
            return defaultValue;

        if (raw is int i) return i;
        if (raw is long l) return (int)l;
        if (raw is JsonElement je)
        {
            if (je.ValueKind == JsonValueKind.Number && je.TryGetInt32(out var ji)) return ji;
            if (je.ValueKind == JsonValueKind.String && int.TryParse(je.GetString(), out var js)) return js;
        }
        if (raw is string s && int.TryParse(s, out var parsed)) return parsed;

        return defaultValue;
    }

    private static TEnum? TryGetEnum<TEnum>(Dictionary<string, object> source, string key)
        where TEnum : struct
    {
        if (!source.TryGetValue(key, out var raw) || raw is null)
            return null;

        if (raw is TEnum e) return e;
        if (raw is JsonElement je)
        {
            if (je.ValueKind == JsonValueKind.String && Enum.TryParse<TEnum>(je.GetString(), true, out var parsed))
                return parsed;
        }
        if (raw is string s && Enum.TryParse<TEnum>(s, true, out var parsedS))
            return parsedS;

        return null;
    }

    private static Dictionary<string, object>? TryGetDictionary(Dictionary<string, object> source, string key)
    {
        if (!source.TryGetValue(key, out var raw) || raw is null)
            return null;

        if (raw is Dictionary<string, object> dict)
            return dict;

        if (raw is JsonElement je && je.ValueKind == JsonValueKind.Object)
        {
            var result = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in je.EnumerateObject())
            {
                result[prop.Name] = prop.Value.ValueKind switch
                {
                    JsonValueKind.Number when prop.Value.TryGetInt32(out var iv) => iv,
                    JsonValueKind.String => prop.Value.GetString() ?? string.Empty,
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => prop.Value.ToString()
                };
            }
            return result;
        }

        return null;
    }

    private sealed class OpcUaCredentialCache
    {
        private string? _username;
        private string? _password;

        public bool HasCredentials => !string.IsNullOrWhiteSpace(_username);
        public bool IsAnonymousOnly => string.IsNullOrWhiteSpace(_username);

        public void Configure(Dictionary<string, object> settings)
        {
            _username = TryGetString(settings, "Username", "User", "UserName", "UserId");
            _password = TryGetString(settings, "Password", "Pass", "Secret");

            if (settings.TryGetValue("Credentials", out var raw) && raw is Dictionary<string, object> dict)
            {
                _username = TryGetString(dict, "Username", "User") ?? _username;
                _password = TryGetString(dict, "Password", "Pass") ?? _password;
            }
        }

        public IUserIdentity CreateIdentity()
        {
            if (!string.IsNullOrWhiteSpace(_username))
            {
                return new UserIdentity(_username, _password ?? string.Empty);
            }
            return CreateAnonymous();
        }

        public IUserIdentity CreateAnonymous() => new UserIdentity(new AnonymousIdentityToken());




    }
}
