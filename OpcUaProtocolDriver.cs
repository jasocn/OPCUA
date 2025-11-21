using System.Linq;
using System.Globalization;
using System.Text.Json;
using IntelliData.Solutions.Protocols.Abstractions;
using Opc.Ua;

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
        _options = new Options
        {
            ApplicationName = TryGetString(optionsDict, "ApplicationName") ?? _options.ApplicationName,
            UseSecurity = TryGetBool(optionsDict, "UseSecurity", _options.UseSecurity),
            AutoAcceptUntrustedCertificates = TryGetBool(optionsDict, "AutoAcceptUntrustedCertificates", _options.AutoAcceptUntrustedCertificates),
            CheckDomain = TryGetBool(optionsDict, "CheckDomain", _options.CheckDomain),
            AppCertStoreType = TryGetString(optionsDict, "AppCertStoreType") ?? _options.AppCertStoreType,
            AppCertStorePath = TryGetString(optionsDict, "AppCertStorePath") ?? _options.AppCertStorePath,
            TrustedStoreType = TryGetString(optionsDict, "TrustedStoreType") ?? _options.TrustedStoreType,
            TrustedStorePath = TryGetString(optionsDict, "TrustedStorePath") ?? _options.TrustedStorePath,
            SessionTimeoutMs = (uint)TryGetInt(optionsDict, "SessionTimeoutMs", (int)_options.SessionTimeoutMs),
            OperationTimeoutMs = TryGetInt(optionsDict, "OperationTimeoutMs", _options.OperationTimeoutMs),
            KeepAliveIntervalMs = TryGetInt(optionsDict, "KeepAliveIntervalMs", _options.KeepAliveIntervalMs),
            ReconnectPeriodMs = TryGetInt(optionsDict, "ReconnectPeriodMs", _options.ReconnectPeriodMs),
            SecurityPolicyUri = TryGetString(optionsDict, "SecurityPolicyUri") ?? _options.SecurityPolicyUri,
            MessageSecurityMode = TryGetEnum<MessageSecurityMode>(optionsDict, "MessageSecurityMode") ?? _options.MessageSecurityMode
        };

        _credentialCache.Configure(settings);

        return Task.CompletedTask;
    }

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
                "STRING" => Convert.ToString(value, CultureInfo.InvariantCulture),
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
        var address = tag.Address ?? new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        return ResolveNodeId(address, tag.Name)
               ?? throw new ArgumentException("Tag must specify NodeId in address or use Name as NodeId.");
    }

    private static string? ResolveNodeId(Dictionary<string, object> address, string? fallback)
    {
        return TryGetString(address, "NodeId", "Id", "Node", "Path")
               ?? (!string.IsNullOrWhiteSpace(fallback) ? fallback : null);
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
