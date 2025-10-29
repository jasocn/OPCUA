using System;
using Opc.Ua;

namespace IntelliData.Solutions.OPCUA
{
    /// <summary>
    /// Strongly-typed single-node subscription.
    /// - Converts DataValue.Value to T (safe conversion)
    /// - Exposes ValueChanged(T? value, DataValue raw)
    /// - Keeps Latest property for convenience
    /// </summary>
    public sealed class SingleNodeSubscription<T> : UaSubscription
    {
        private readonly string _displayName;
        private readonly NodeId _nodeId;

        public event Action<T?, DataValue>? ValueChanged;
        public T? Latest { get; private set; }

        public SingleNodeSubscription(string displayName, NodeId nodeId, UaSubscriptionOptions? options = null)
            : base(options)
        {
            _displayName = displayName;
            _nodeId = nodeId;
            AddItem(new MonitoredItemDefinition(displayName, nodeId, QueueSize: 20, DiscardOldest: true));
        }

        protected override void OnItemChanged(ItemChange change)
        {
            if (!string.Equals(change.DisplayName, _displayName, StringComparison.Ordinal)) return;

            var dv = change.Value;
            if (!StatusCode.IsGood(dv.StatusCode))
            {
                ValueChanged?.Invoke(default, dv);
                return;
            }

            var val = TryConvert<T>(dv.Value);
            Latest = val;
            ValueChanged?.Invoke(val, dv);
        }

        private static TOut? TryConvert<TOut>(object? input)
        {
            if (input is null) return default;
            try
            {
                if (input is TOut ok) return ok;
                var target = Nullable.GetUnderlyingType(typeof(TOut)) ?? typeof(TOut);
                return (TOut?)Convert.ChangeType(input, target);
            }
            catch
            {
                return default;
            }
        }
    }
}
