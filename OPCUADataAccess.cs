using System.Collections.Concurrent;
using Opc.Ua;
using Opc.Ua.Client;

namespace IntelliData.Solutions.OPCUA
{
    public static class OPCUADataAccess
    {
        private static readonly ConcurrentDictionary<string, NodeId> _nodeIdCache = new();
        private static readonly int _defaultNamespaceIndex =
            int.TryParse(Environment.GetEnvironmentVariable("OPCUA_DEFAULT_NS"), out var ns) ? ns : 2;

        private static NodeId GetNodeId(string nodeId)
        {
            return _nodeIdCache.GetOrAdd(nodeId, s =>
            {
                var text = s?.Trim() ?? throw new ArgumentNullException(nameof(nodeId));
                if (string.IsNullOrWhiteSpace(text))
                    throw new ArgumentException("NodeId is empty", nameof(nodeId));

                if (text.IndexOf("ns=", StringComparison.OrdinalIgnoreCase) >= 0)
                    return new NodeId(text);

                if (text.StartsWith("s=", StringComparison.OrdinalIgnoreCase) ||
                    text.StartsWith("i=", StringComparison.OrdinalIgnoreCase) ||
                    text.StartsWith("g=", StringComparison.OrdinalIgnoreCase) ||
                    text.StartsWith("b=", StringComparison.OrdinalIgnoreCase))
                {
                    return new NodeId($"ns={_defaultNamespaceIndex};{text}");
                }

                if (uint.TryParse(text, out var numeric))
                    return new NodeId(numeric);

                return new NodeId($"ns={_defaultNamespaceIndex};s={text}");
            });
        }

        public static object? ReadValue(string nodeId)
        {
            var dict = ReadMany(new[] { nodeId });
            if (!dict.TryGetValue(nodeId, out var dv) || dv is null)
                throw new OpcDataException($"Read failed: node '{nodeId}' returned no value.");

            if (StatusCode.IsBad(dv.StatusCode))
                throw new OpcDataException($"Read failed: node '{nodeId}' status {dv.StatusCode}.");

            return dv.Value;
        }

        public static T? ReadValue<T>(string nodeId)
        {
            var val = ReadValue(nodeId);
            if (val is null) return default;
            if (val is T cast) return cast;

            try
            {
                object converted = Convert.ChangeType(val, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T));
                return (T)converted;
            }
            catch (Exception ex)
            {
                throw new OpcDataException($"Read failed: node '{nodeId}' value cannot be converted to {typeof(T).Name}.", ex);
            }
        }

        public static void WriteValue(string nodeId, object value)
        {
            var results = WriteMany(new[] { (nodeId, value) });
            var status = results.Count > 0 ? results[0] : (StatusCode)StatusCodes.Bad;
            if (StatusCode.IsBad(status))
                throw new OpcDataException($"Write failed: node '{nodeId}' status {status}.");
        }

        public static Dictionary<string, DataValue> ReadMany(IEnumerable<string> nodeIds)
        {
            var ids = nodeIds as string[] ?? nodeIds.ToArray();
            if (ids.Length == 0) return new();

            try
            {
                return OPCUAClientManager.Instance.WithSession(s =>
                {
                    var toRead = new ReadValueIdCollection();
                    foreach (var n in ids)
                    {
                        toRead.Add(new ReadValueId
                        {
                            NodeId = GetNodeId(n),
                            AttributeId = Attributes.Value
                        });
                    }

                    s.Read(null, 0, TimestampsToReturn.Both, toRead,
                           out DataValueCollection results,
                           out DiagnosticInfoCollection _);

                    var dict = new Dictionary<string, DataValue>(ids.Length);
                    for (int i = 0; i < ids.Length; i++)
                    {
                        dict[ids[i]] = results[i];
                    }
                    return dict;
                });
            }
            catch (OpcDataException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new OpcDataException($"Read failed: {ex.Message}", ex);
            }
        }

        public static List<StatusCode> WriteMany(IEnumerable<(string nodeId, object value)> items)
        {
            var arr = items as (string nodeId, object value)[] ?? items.ToArray();
            if (arr.Length == 0) return new();

            try
            {
                return OPCUAClientManager.Instance.WithSession(s =>
                {
                    var toWrite = new WriteValueCollection();
                    foreach (var (nodeId, value) in arr)
                    {
                        toWrite.Add(new WriteValue
                        {
                            NodeId = GetNodeId(nodeId),
                            AttributeId = Attributes.Value,
                            Value = new DataValue(new Variant(value))
                        });
                    }

                    s.Write(null, toWrite,
                        out StatusCodeCollection results,
                        out DiagnosticInfoCollection _);

                    var list = new List<StatusCode>(results.Count);
                    for (int i = 0; i < results.Count; i++)
                        list.Add(results[i]);
                    return list;
                });
            }
            catch (OpcDataException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new OpcDataException($"Write failed: {ex.Message}", ex);
            }
        }

        public static async Task<T?> ReadValueAsync<T>(string nodeId, CancellationToken ct = default)
        {
            var dict = await ReadManyAsync(new[] { nodeId }, ct).ConfigureAwait(false);
            if (!dict.TryGetValue(nodeId, out var dv) || dv is null)
                throw new OpcDataException($"Read failed: node '{nodeId}' returned no value.");

            if (StatusCode.IsBad(dv.StatusCode))
                throw new OpcDataException($"Read failed: node '{nodeId}' status {dv.StatusCode}.");

            var val = dv.Value;
            if (val is null) return default;
            if (val is T cast) return cast;

            try
            {
                object converted = Convert.ChangeType(val, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T));
                return (T)converted;
            }
            catch (Exception ex)
            {
                throw new OpcDataException($"Read failed: node '{nodeId}' value cannot be converted to {typeof(T).Name}.", ex);
            }
        }

        public static async Task WriteValueAsync(string nodeId, object value, CancellationToken ct = default)
        {
            var results = await WriteManyAsync(new[] { (nodeId, value) }, ct).ConfigureAwait(false);
            var status = results.Count > 0 ? results[0] : (StatusCode)StatusCodes.Bad;
            if (StatusCode.IsBad(status))
                throw new OpcDataException($"Write failed: node '{nodeId}' status {status}.");
        }

        public static async Task<Dictionary<string, DataValue>> ReadManyAsync(IEnumerable<string> nodeIds, CancellationToken ct = default)
        {
            var ids = nodeIds as string[] ?? nodeIds.ToArray();
            if (ids.Length == 0) return new();

            try
            {
                return await OPCUAClientManager.Instance.WithSessionAsync(async (Session s) =>
                {
                    var toRead = new ReadValueIdCollection();
                    foreach (var n in ids)
                    {
                        toRead.Add(new ReadValueId
                        {
                            NodeId = GetNodeId(n),
                            AttributeId = Attributes.Value
                        });
                    }

                    s.Read(null, 0, TimestampsToReturn.Both, toRead,
                           out DataValueCollection results,
                           out DiagnosticInfoCollection _);

                    var dict = new Dictionary<string, DataValue>(ids.Length);
                    for (int i = 0; i < ids.Length; i++)
                    {
                        dict[ids[i]] = results[i];
                    }
                    return await Task.FromResult(dict).ConfigureAwait(false);
                }, ct).ConfigureAwait(false);
            }
            catch (OpcDataException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new OpcDataException($"Read failed: {ex.Message}", ex);
            }
        }


        public static async Task<List<StatusCode>> WriteManyAsync(IEnumerable<(string nodeId, object value)> items, CancellationToken ct = default)
        {
            var arr = items as (string nodeId, object value)[] ?? items.ToArray();
            if (arr.Length == 0) return new();

            try
            {
                return await OPCUAClientManager.Instance.WithSessionAsync(async (Session s) =>
                {
                    var toWrite = new WriteValueCollection();
                    foreach (var (nodeId, value) in arr)
                    {
                        toWrite.Add(new WriteValue
                        {
                            NodeId = GetNodeId(nodeId),
                            AttributeId = Attributes.Value,
                            Value = new DataValue(new Variant(value))
                        });
                    }

                    s.Write(null, toWrite,
                        out StatusCodeCollection results,
                        out DiagnosticInfoCollection _);

                    var list = new List<StatusCode>(results.Count);
                    for (int i = 0; i < results.Count; i++)
                        list.Add(results[i]);
                    return await Task.FromResult(list).ConfigureAwait(false);
                }, ct).ConfigureAwait(false);
            }
            catch (OpcDataException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new OpcDataException($"Write failed: {ex.Message}", ex);
            }
        }
    }
}
