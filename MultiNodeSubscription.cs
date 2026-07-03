using System;
using System.Collections.Generic;
using Opc.Ua;

namespace IntelliData.Solutions.OPCUA
{
    /// <summary>
    /// 多点位订阅基类（风格与 S7 监控类一致）：
    /// - 订阅点位在初始化时传入
    /// - 值变化通过模板方法 ValueChangeSubscription 回调
    /// - 单点回调异常不会影响其它点位
    /// </summary>
    public abstract class MultiNodeSubscription : UaSubscription
    {
        private event Action<string, DataValue>? ValueChanged;

        public event Action<Exception>? OnError;

        protected MultiNodeSubscription(IEnumerable<MonitoredItemDefinition> items, UaSubscriptionOptions? options = null)
            : base(options)
        {
            if (items is not null)
            {
                AddItems(items);
            }

            ValueChanged += ValueChangeSubscription;
        }

        protected abstract void ValueChangeSubscription(string key, DataValue value);

        protected override void OnBatchChanged(BatchChange batch)
        {
            foreach (var (name, dv) in batch.Changes)
            {
                try
                {
                    ValueChanged?.Invoke(name, dv);
                }
                catch (Exception ex)
                {
                    OnError?.Invoke(ex);
                }
            }
        }
    }
}
