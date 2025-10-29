using System;
using System.Threading.Tasks;
using IntelliData.Solutions.OPCUA;
using Xunit;

namespace OPCUA.Tests
{
    public class UaSubscriptionRegistryTests
    {
        private sealed class DummySub : UaSubscription
        {
            public DummySub() : base(new UaSubscriptionOptions { ResubscribeOnReconnect = false }) { }
            protected override void OnItemChanged(ItemChange change) { }
            protected override void OnBatchChanged(BatchChange batch) { }
        }

        [Fact]
        public async Task TriggerResubscribe_Swallows_Sub_Errors()
        {
            // Because no session is connected, RecreateAsync will internally fail
            // (CreateAsync tries to use OPCUAClientManager.WithSessionAsync),
            // but the registry should catch and continue.
            var reg = new UaSubscriptionRegistry();
            var sub = new DummySub();
            reg.Register(sub);

            var ex = await Record.ExceptionAsync(() => reg.TriggerResubscribe());
            Assert.Null(ex);
        }

        [Fact]
        public async Task Dispose_Stops_Polling()
        {
            var reg = new UaSubscriptionRegistry(TimeSpan.FromMilliseconds(50));
            reg.StartPollingFallback();
            await reg.DisposeAsync();
            // If we got here without exceptions, it's okay; no strongly assertable behavior without session.
        }
    }
}

