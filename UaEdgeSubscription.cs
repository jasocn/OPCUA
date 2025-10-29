using System;
using System.Collections.Generic;
using Opc.Ua;

namespace IntelliData.Solutions.OPCUA
{
    /// <summary>
    /// Inheritable "edge" (value-change) subscription on top of UaSubscription.
    /// - Implement TryConvert and OnValueChanged in subclasses
    /// - Use Watch(...) to add nodes; displayName is the key
    /// - EmitFirst controls whether to fire on the very first value
    /// - FireOnBadValue controls whether to fire when StatusCode is Bad
    /// - Numeric nodes can use per-key epsilon to suppress jitter
    /// </summary>
    public abstract class UaEdgeSubscription<T> : UaSubscription
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, (bool has, T last)> _last = new(StringComparer.Ordinal);
        private readonly Dictionary<string, double?> _epsilons = new(StringComparer.Ordinal);

        protected UaEdgeSubscription(UaSubscriptionOptions? options = null) : base(options) { }

        public bool EmitFirst { get; set; } = true;
        public bool FireOnBadValue { get; set; } = false;

        protected abstract bool TryConvert(object? raw, out T value);
        protected abstract void OnValueChanged(string key, T newValue, T? oldValue, DataValue raw);

        protected virtual bool AreEqual(string key, in T a, in T b)
        {
            if (_epsilons.TryGetValue(key, out var eps) && eps.HasValue)
            {
                static double ToDouble(object x) => Convert.ToDouble(x);
                try { return Math.Abs(ToDouble(a!) - ToDouble(b!)) <= eps.Value; }
                catch { /* non-numeric: fall back to default */ }
            }
            return EqualityComparer<T>.Default.Equals(a, b);
        }

        public UaEdgeSubscription<T> Watch(
            string displayName,
            NodeId nodeId,
            double? epsilon = null,
            int samplingIntervalMs = -1,
            uint queueSize = 20,
            bool discardOldest = true,
            MonitoringFilter? filter = null)
        {
            var def = new MonitoredItemDefinition(displayName, nodeId,
                SamplingIntervalMs: samplingIntervalMs,
                QueueSize: queueSize,
                DiscardOldest: discardOldest,
                Filter: filter);
            base.AddItem(def);
            lock (_gate)
            {
                _epsilons[displayName] = epsilon;
                _last.Remove(displayName);
            }
            return this;
        }

        public UaEdgeSubscription<T> WatchSingle(string key, string nodeIdString, double? epsilon = null)
            => Watch(key, new NodeId(nodeIdString), epsilon);

        protected override void OnItemChanged(ItemChange change)
        {
            var dv = change.Value;

            if (!FireOnBadValue && StatusCode.IsBad(dv.StatusCode))
                return;

            if (!TryConvert(dv.Value, out var current))
                return;

            (bool has, T last) state;
            bool fire = false;
            T? oldValue = default;

            lock (_gate)
            {
                _last.TryGetValue(change.DisplayName, out state);
                if (!state.has)
                {
                    if (EmitFirst) { fire = true; oldValue = default; }
                    _last[change.DisplayName] = (true, current);
                }
                else
                {
                    if (!AreEqual(change.DisplayName, current, state.last))
                    {
                        fire = true;
                        oldValue = state.last;
                        _last[change.DisplayName] = (true, current);
                    }
                }
            }

            if (fire)
            {
                try { OnValueChanged(change.DisplayName, current, oldValue, dv); }
                catch { /* protect user callback */ }
            }
        }
    }
}
