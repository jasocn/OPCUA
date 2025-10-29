using System;
using System.Collections.Generic;
using Opc.Ua;

namespace IntelliData.Solutions.OPCUA
{
    /// <summary>
    /// Example inheritable multi-node subscription.
    /// - Override OnBatchChanged to process merged updates efficiently
    /// - Offers a simple map of DisplayName -> handler
    /// </summary>
    public class MultiNodeSubscription : UaSubscription
    {
        private readonly Dictionary<string, Action<DataValue>> _handlers = new(StringComparer.Ordinal);

        public MultiNodeSubscription(UaSubscriptionOptions? options = null) : base(options) { }

        public MultiNodeSubscription Map(string displayName, Action<DataValue> handler)
        {
            _handlers[displayName] = handler;
            return this;
        }

        protected override void OnBatchChanged(BatchChange batch)
        {
            foreach (var (name, dv) in batch.Changes)
            {
                if (_handlers.TryGetValue(name, out var h))
                {
                    try { h(dv); } catch { /* user handler error */ }
                }
            }
        }
    }
}
