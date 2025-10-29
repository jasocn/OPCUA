using System;
using System.Collections.Generic;
using System.Reflection;
using IntelliData.Solutions.OPCUA;
using Opc.Ua;
using Xunit;

namespace OPCUA.Tests
{
    public class UaEdgeSubscriptionTests
    {
        private sealed class DoubleEdgeSub : UaEdgeSubscription<double>
        {
            public List<(string key, double value, double old, bool hasOld, DataValue raw)> Events { get; } = new();
            private bool _hasOld;

            public DoubleEdgeSub(UaSubscriptionOptions? options = null) : base(options) { }

            protected override bool TryConvert(object? raw, out double value)
            {
                try { value = Convert.ToDouble(raw); return true; }
                catch { value = default; return false; }
            }

            protected override void OnValueChanged(string key, double newValue, double oldValue, DataValue raw)
            {
                Events.Add((key, newValue, oldValue, _hasOld, raw));
                _hasOld = true;
            }
        }

        private static void InvokeOnItemChanged(UaSubscription sub, ItemChange change)
        {
            var mi = typeof(UaSubscription).GetMethod("OnItemChanged", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(mi);
            mi!.Invoke(sub, new object[] { change });
        }

        private static DataValue Dv(object? value, StatusCode? status = null)
        {
            var dv = new DataValue(new Variant(value));
            if (status.HasValue) dv.StatusCode = status.Value;
            return dv;
        }

        [Fact]
        public void Emits_First_And_Respects_Epsilon()
        {
            var sub = new DoubleEdgeSub();
            sub.Watch("A", new NodeId("ns=2;s=A"), epsilon: 0.5);

            // first value -> emits (EmitFirst = true)
            InvokeOnItemChanged(sub, new ItemChange("A", Dv(10.0, StatusCodes.Good), DateTime.UtcNow));
            Assert.Single(sub.Events);
            Assert.Equal(10.0, sub.Events[0].value);
            Assert.False(sub.Events[0].hasOld);

            // within epsilon -> no event
            InvokeOnItemChanged(sub, new ItemChange("A", Dv(10.2, StatusCodes.Good), DateTime.UtcNow));
            Assert.Single(sub.Events);

            // outside epsilon -> event with old value
            InvokeOnItemChanged(sub, new ItemChange("A", Dv(10.6, StatusCodes.Good), DateTime.UtcNow));
            Assert.Equal(2, sub.Events.Count);
            Assert.Equal(10.6, sub.Events[1].value);
            Assert.True(sub.Events[1].hasOld);
            Assert.Equal(10.0, sub.Events[1].old);
        }

        [Fact]
        public void Honors_FireOnBadValue_Flag()
        {
            var sub = new DoubleEdgeSub { FireOnBadValue = false };
            sub.Watch("B", new NodeId("ns=2;s=B"));

            // Bad status with default flag -> suppressed
            InvokeOnItemChanged(sub, new ItemChange("B", Dv(1.0, StatusCodes.Bad), DateTime.UtcNow));
            Assert.Empty(sub.Events);

            // Enable and send Bad -> should emit first
            sub.FireOnBadValue = true;
            InvokeOnItemChanged(sub, new ItemChange("B", Dv(1.0, StatusCodes.Bad), DateTime.UtcNow));
            Assert.Single(sub.Events);
        }

        [Fact]
        public void NonConvertible_Raw_Is_Ignored()
        {
            var sub = new DoubleEdgeSub();
            sub.Watch("X", new NodeId("ns=2;s=X"));
            InvokeOnItemChanged(sub, new ItemChange("X", Dv("not-a-number", StatusCodes.Good), DateTime.UtcNow));
            Assert.Empty(sub.Events);
        }
    }
}
