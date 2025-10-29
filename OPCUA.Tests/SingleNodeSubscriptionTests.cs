using System;
using System.Collections.Generic;
using System.Reflection;
using IntelliData.Solutions.OPCUA;
using Opc.Ua;
using Xunit;

namespace OPCUA.Tests
{
    public class SingleNodeSubscriptionTests
    {
        private static void InvokeOnItemChanged<T>(SingleNodeSubscription<T> sub, ItemChange change)
        {
            var mi = typeof(SingleNodeSubscription<T>).GetMethod("OnItemChanged", BindingFlags.Instance | BindingFlags.NonPublic);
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
        public void Converts_And_Raises_ValueChanged_For_Good_Status()
        {
            var sub = new SingleNodeSubscription<int>("Speed", new NodeId("ns=2;s=Speed"));
            var received = new List<(int? v, DataValue dv)>();
            sub.ValueChanged += (v, dv) => received.Add((v, dv));

            // int value
            InvokeOnItemChanged(sub, new ItemChange("Speed", Dv(42, StatusCodes.Good), DateTime.UtcNow));
            Assert.Single(received);
            Assert.Equal(42, sub.Latest);
            Assert.Equal(42, received[^1].v);

            // convertible string
            InvokeOnItemChanged(sub, new ItemChange("Speed", Dv("123", StatusCodes.Good), DateTime.UtcNow));
            Assert.Equal(2, received.Count);
            Assert.Equal(123, sub.Latest);
            Assert.Equal(123, received[^1].v);

            // double to int (banker's rounding)
            InvokeOnItemChanged(sub, new ItemChange("Speed", Dv(12.7, StatusCodes.Good), DateTime.UtcNow));
            Assert.Equal(3, received.Count);
            Assert.Equal(13, sub.Latest);
            Assert.Equal(13, received[^1].v);

            // non-convertible -> default 0
            InvokeOnItemChanged(sub, new ItemChange("Speed", Dv("abc", StatusCodes.Good), DateTime.UtcNow));
            Assert.Equal(4, received.Count);
            Assert.Equal(0, sub.Latest);
            Assert.Equal(0, received[^1].v);
        }

        [Fact]
        public void Bad_Status_Raises_Default_And_DoesNot_Update_Latest()
        {
            var sub = new SingleNodeSubscription<int>("Speed", new NodeId("ns=2;s=Speed"));
            var received = new List<(int? v, DataValue dv)>();
            sub.ValueChanged += (v, dv) => received.Add((v, dv));

            // Good first to set Latest
            InvokeOnItemChanged(sub, new ItemChange("Speed", Dv(7, StatusCodes.Good), DateTime.UtcNow));
            Assert.Equal(7, sub.Latest);

            // Then Bad status -> event fires with default, Latest unchanged
            InvokeOnItemChanged(sub, new ItemChange("Speed", Dv(999, StatusCodes.Bad), DateTime.UtcNow));
            Assert.Equal(2, received.Count);
            Assert.Equal(0, received[^1].v); // default for int
            Assert.Equal(7, sub.Latest);
        }

        [Fact]
        public void Ignores_Other_DisplayName()
        {
            var sub = new SingleNodeSubscription<int>("Speed", new NodeId("ns=2;s=Speed"));
            int callCount = 0;
            sub.ValueChanged += (_, __) => callCount++;

            InvokeOnItemChanged(sub, new ItemChange("Other", Dv(1, StatusCodes.Good), DateTime.UtcNow));
            Assert.Equal(0, callCount);
            Assert.Equal(0, sub.Latest);
        }
    }
}
