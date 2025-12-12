using System;
using System.Collections.Concurrent;
using Opc.Ua;
using Opc.Ua.Client;

namespace IntelliData.Solutions.OPCUA
{
    /// <summary>
    /// Production-oriented data access helper.
    /// - Keeps backward-compatible static APIs (ReadNodeValue/WriteNodeValue + Async)
    /// - Adds batch APIs for efficiency (ReadManyAsync/WriteManyAsync)
    /// - Adds typed helpers (ReadValueAsync&lt;T&gt;)
    /// - Caches parsed NodeId to avoid repeated parsing overhead
    /// - Uses OPCUAClientManager.WithSessionAsync for controlled access
    /// </summary>
    public static class OPCUADataAccess
    {
        private static readonly ConcurrentDictionary<string, NodeId> _nodeIdCache = new();
        private static readonly int _defaultNamespaceIndex =
            int.TryParse(Environment.GetEnvironmentVariable("OPCUA_DEFAULT_NS"), out var ns) ? ns : 2;

        private static NodeId GetNodeId(string nodeId)
        {
            // NodeId parsing is cheap but can be hot in loops; cache to avoid allocations.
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

        // ------------- Backward-compatible sync wrappers -------------
        public static object? ReadNodeValue(string nodeId)
        {
            try
            {
                return ReadValueAsync<object>(nodeId).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error reading OPC UA node {nodeId}: {ex.Message}");
                return null;
            }
        }

        public static void WriteNodeValue(string nodeId, object value)
        {
            try
            {
                var status = WriteValueAsync(nodeId, value).GetAwaiter().GetResult();
                if (StatusCode.IsBad(status))
                    throw new Exception($"Write failed: {status}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error writing OPC UA node {nodeId}: {ex.Message}");
            }
        }

        // ------------- Preferred asynchronous APIs -------------

        /// <summary>
        /// Read a single value and attempt to convert to T.
        /// </summary>
        public static async Task<T?> ReadValueAsync<T>(string nodeId, CancellationToken ct = default)
        {
            var dict = await ReadManyAsync(new[] { nodeId }, ct).ConfigureAwait(false);
            var dv = dict.TryGetValue(nodeId, out var v) ? v : default;
            if (dv == null) return default;
            var val = dv.Value;
            if (val is null) return default;

            if (val is T cast)
                return cast;

            try
            {
                // Basic conversion for numeric/string compatible types.
                object converted = Convert.ChangeType(val, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T));
                return (T)converted;
            }
            catch
            {
                // As a last resort try raw cast (may throw).
                try { return (T)val; } catch { return default; }
            }
        }

        /// <summary>
        /// Write a single value. Returns OPC UA StatusCode.
        /// </summary>
        public static async Task<StatusCode> WriteValueAsync(string nodeId, object value, CancellationToken ct = default)
        {
            var results = await WriteManyAsync(new[] { (nodeId, value) }, ct).ConfigureAwait(false);
            return results.Count > 0 ? results[0] : StatusCodes.Bad;
        }

        /// <summary>
        /// Batch-read multiple nodeIds. Returns dictionary: nodeId -&gt; DataValue.
        /// </summary>
        public static async Task<Dictionary<string, DataValue>> ReadManyAsync(IEnumerable<string> nodeIds, CancellationToken ct = default)
        {
            var ids = nodeIds as string[] ?? nodeIds.ToArray();
            if (ids.Length == 0) return new();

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

                // Synchronous UA call; keep async-friendly signature by wrapping result.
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

        /// <summary>
        /// Batch-write multiple items.
        /// </summary>
        public static async Task<List<StatusCode>> WriteManyAsync(IEnumerable<(string nodeId, object value)> items, CancellationToken ct = default)
        {
            var arr = items as (string nodeId, object value)[] ?? items.ToArray();
            if (arr.Length == 0) return new();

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
    }
}
