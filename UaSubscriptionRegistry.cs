using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace IntelliData.Solutions.OPCUA
{
    /// <summary>
    /// Optional registry that auto re-creates registered subscriptions after reconnect.
    /// - Uses OPCUAClientManager.Reconnected event for immediate recovery
    /// - Also provides a polling fallback if needed
    /// </summary>
    public sealed class UaSubscriptionRegistry : IAsyncDisposable
    {
        private readonly HashSet<UaSubscription> _subs = new();
        private readonly TimeSpan _probeInterval;
        private readonly object _gate = new();
        private CancellationTokenSource? _cts;
        private Task? _loop;
        private bool _lastConnected;

        public UaSubscriptionRegistry(TimeSpan? probeInterval = null)
        {
            _probeInterval = probeInterval ?? TimeSpan.FromSeconds(10);
            OPCUAClientManager.Instance.Reconnected += OnReconnected;
        }

        public void Register(UaSubscription sub)
        {
            lock (_gate) _subs.Add(sub);
        }

        public void Unregister(UaSubscription sub)
        {
            lock (_gate) _subs.Remove(sub);
        }

        public void StartPollingFallback()
        {
            if (_cts != null) return;
            _cts = new CancellationTokenSource();
            _loop = Task.Run(() => MonitorLoopAsync(_cts.Token));
        }

        private async Task MonitorLoopAsync(CancellationToken ct)
        {
            var timer = new PeriodicTimer(_probeInterval);
            _lastConnected = OPCUAClientManager.Instance.IsConnected();

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await timer.WaitForNextTickAsync(ct).ConfigureAwait(false);
                    var connected = OPCUAClientManager.Instance.IsConnected();
                    if (connected && !_lastConnected)
                    {
                        await TriggerResubscribe().ConfigureAwait(false);
                    }
                    _lastConnected = connected;
                }
                catch (OperationCanceledException) { }
                catch { /* ignore */ }
            }
        }

        private async void OnReconnected()
        {
            try { await TriggerResubscribe().ConfigureAwait(false); }
            catch { /* ignore */ }
        }

        public async Task TriggerResubscribe()
        {
            List<UaSubscription> snapshot;
            lock (_gate) snapshot = new List<UaSubscription>(_subs);

            foreach (var sub in snapshot)
            {
                try { await sub.RecreateAsync().ConfigureAwait(false); }
                catch { /* ignore one failure and continue */ }
            }
        }

        public async ValueTask DisposeAsync()
        {
            OPCUAClientManager.Instance.Reconnected -= OnReconnected;

            if (_cts is not null)
            {
                _cts.Cancel();
                try { if (_loop is not null) await _loop.ConfigureAwait(false); } catch (OperationCanceledException) { }
                _cts.Dispose();
                _cts = null;
                _loop = null;
            }
        }
    }
}
