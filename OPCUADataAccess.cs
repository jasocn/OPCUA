using System.Collections.Concurrent;
using Opc.Ua;
using Opc.Ua.Client;

namespace IntelliData.Solutions.OPCUA
{
    /// <summary>
    /// OPC UA 静态数据访问层（风格与 S7Core.PLCDataAccess 保持一致）：
    /// - 同步方法在失败时抛出 OpcDataException（不再 Console.WriteLine 吞异常）
    /// - 通过 OPCUAClientManager.WithSession 进行受控访问
    /// - 提供批量 API（ReadMany/WriteMany）与类型化读取（ReadValue&lt;T&gt;）
    /// - 缓存已解析的 NodeId，避免循环中重复解析开销
    /// - 保留 async 版本，便于在异步环境使用
    /// </summary>
    public static class OPCUADataAccess
    {
        private static readonly ConcurrentDictionary<string, NodeId> _nodeIdCache = new();
        private static readonly int _defaultNamespaceIndex =
            int.TryParse(Environment.GetEnvironmentVariable("OPCUA_DEFAULT_NS"), out var ns) ? ns : 2;

        private static NodeId GetNodeId(string nodeId)
        {
            // NodeId 解析开销虽小，但在循环中会成为热点；缓存以避免重复分配
            return _nodeIdCache.GetOrAdd(nodeId, s =>
            {
                var text = s?.Trim() ?? throw new ArgumentNullException(nameof(nodeId));
                if (string.IsNullOrWhiteSpace(text))
                    throw new ArgumentException("NodeId is empty", nameof(nodeId));

                // 已包含 ns= 的完整 NodeId
                if (text.IndexOf("ns=", StringComparison.OrdinalIgnoreCase) >= 0)
                    return new NodeId(text);

                // 仅有标识符（s=/i=/g=/b= 或纯数字），自动补默认命名空间
                if (text.StartsWith("s=", StringComparison.OrdinalIgnoreCase) ||
                    text.StartsWith("i=", StringComparison.OrdinalIgnoreCase) ||
                    text.StartsWith("g=", StringComparison.OrdinalIgnoreCase) ||
                    text.StartsWith("b=", StringComparison.OrdinalIgnoreCase))
                {
                    return new NodeId($"ns={_defaultNamespaceIndex};{text}");
                }

                // 纯数字，按数值 NodeId，默认 ns=0
                if (uint.TryParse(text, out var numeric))
                    return new NodeId(numeric);

                // 纯字符串，按字符串标识符并补默认命名空间
                return new NodeId($"ns={_defaultNamespaceIndex};s={text}");
            });
        }

        // ------------- 同步 API（失败抛出 OpcDataException，风格对齐 PLCDataAccess）-------------

        /// <summary>
        /// 读取单个节点的原始值（DataValue.Value）。失败时抛出 OpcDataException。
        /// </summary>
        public static object? ReadValue(string nodeId)
        {
            var dict = ReadMany(new[] { nodeId });
            if (!dict.TryGetValue(nodeId, out var dv) || dv is null)
                throw new OpcDataException($"Read failed: node '{nodeId}' returned no value.");

            if (StatusCode.IsBad(dv.StatusCode))
                throw new OpcDataException($"Read failed: node '{nodeId}' status {dv.StatusCode}.");

            return dv.Value;
        }

        /// <summary>
        /// 读取单个节点并转换为 T。失败时抛出 OpcDataException。
        /// </summary>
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

        /// <summary>
        /// 写入单个节点。写入失败（状态为 Bad）时抛出 OpcDataException。
        /// </summary>
        public static void WriteValue(string nodeId, object value)
        {
            var results = WriteMany(new[] { (nodeId, value) });
            var status = results.Count > 0 ? results[0] : (StatusCode)StatusCodes.Bad;
            if (StatusCode.IsBad(status))
                throw new OpcDataException($"Write failed: node '{nodeId}' status {status}.");
        }

        /// <summary>
        /// 批量读取多个节点。返回字典：nodeId -&gt; DataValue。失败时抛出 OpcDataException。
        /// </summary>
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

        /// <summary>
        /// 批量写入多个节点。返回每个写入的 StatusCode。失败时抛出 OpcDataException。
        /// </summary>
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

        // ------------- 异步 API（失败抛出 OpcDataException）-------------

        /// <summary>
        /// 读取单个值并尝试转换为 T。失败时抛出 OpcDataException。
        /// </summary>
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

        /// <summary>
        /// 写入单个值。写入失败（状态为 Bad）时抛出 OpcDataException。
        /// </summary>
        public static async Task WriteValueAsync(string nodeId, object value, CancellationToken ct = default)
        {
            var results = await WriteManyAsync(new[] { (nodeId, value) }, ct).ConfigureAwait(false);
            var status = results.Count > 0 ? results[0] : (StatusCode)StatusCodes.Bad;
            if (StatusCode.IsBad(status))
                throw new OpcDataException($"Write failed: node '{nodeId}' status {status}.");
        }

        /// <summary>
        /// 批量读取多个节点。返回字典：nodeId -&gt; DataValue。失败时抛出 OpcDataException。
        /// </summary>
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

        /// <summary>
        /// 批量写入多个节点。返回每个写入的 StatusCode。失败时抛出 OpcDataException。
        /// </summary>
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
