using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Opc.Ua;
using Opc.Ua.Client;

namespace IntelliData.Solutions.OPCUA
{
    /// <summary>
    /// Production-ready inheritable OPC UA subscription base.
    /// - Supports single/multiple monitored items
    /// - Two dispatch modes: Direct (low-latency, lightweight work) and Buffered (safe for heavy work)
    /// - Bounded channel with configurable overflow policy (drop-oldest or wait)
    /// - Batch merge window & max batch size for coalescing frequent updates
    /// - Clean disposal, server-side deletion
    /// - Optional automatic re-subscribe on OPCUAClientManager.Reconnected
    /// </summary>
    public abstract class UaSubscription : IAsyncDisposable
    {
        private readonly object _gate = new();
        private readonly List<MonitoredItemDefinition> _items = new();
        private readonly UaSubscriptionOptions _opt;
        private Session? _session;
        private Subscription? _subscription;

        // Buffered dispatch infra
        private Channel<ItemChange>? _channel;
        private CancellationTokenSource? _cts;
        private Task? _consumerTask;

        // Re-subscribe hook
        private bool _autoHooked;
        private bool _recreating;

        protected UaSubscription(UaSubscriptionOptions? options = null)
        {
            _opt = options ?? new UaSubscriptionOptions();
        }

        /// <summary>Raised for each single item change (after virtual OnItemChanged).</summary>
        public event Action<ItemChange>? ItemChanged;

        /// <summary>Raised for a merged batch change (after virtual OnBatchChanged).</summary>
        public event Action<BatchChange>? BatchChanged;

        public bool IsCreated => _subscription != null;

        /// <summary>Add a monitored item definition.</summary>
        public UaSubscription AddItem(MonitoredItemDefinition item)
        {
            lock (_gate) _items.Add(item);
            return this;
        }

        /// <summary>Add multiple monitored items.</summary>
        public UaSubscription AddItems(IEnumerable<MonitoredItemDefinition> items)
        {
            lock (_gate) _items.AddRange(items);
            return this;
        }

        /// <summary>
        /// Create the subscription on the current session (obtained via OPCUAClientManager).
        /// Safe to call multiple times; subsequent calls are no-ops if already created.
        /// </summary>
        public async Task CreateAsync(CancellationToken ct = default)
        {
            if (IsCreated) return;

            await EnsureBufferedDispatcherAsync().ConfigureAwait(false);

            _subscription = await OPCUAClientManager.Instance.WithSessionAsync(async (Session s) =>
            {
                _session = s;

                var sub = new Subscription(s.DefaultSubscription)
                {
                    DisplayName = _opt.Name,
                    PublishingInterval = _opt.PublishingIntervalMs,
                    PublishingEnabled = true
                };

                List<MonitoredItem> list;
                lock (_gate)
                {
                    list = new List<MonitoredItem>(_items.Count);
                    foreach (var d in _items)
                    {
                        var mi = new MonitoredItem(sub.DefaultItem)
                        {
                            DisplayName = d.DisplayName,
                            StartNodeId = d.NodeId,
                            AttributeId = d.AttributeId,
                            SamplingInterval = d.SamplingIntervalMs,
                            QueueSize = d.QueueSize,
                            DiscardOldest = d.DiscardOldest
                        };
                        if (d.Filter != null) mi.Filter = d.Filter;
                        mi.Notification += OnUaNotification;
                        list.Add(mi);
                    }
                }

                sub.AddItems(list);
                s.AddSubscription(sub);
                sub.Create();
                return await Task.FromResult(sub).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);

            HookAutoResubscribe();
        }

        /// <summary>
        /// Re-create the subscription (e.g., after reconnect). Thread-safe no-op if a recreate is already running.
        /// </summary>
        public async Task RecreateAsync(CancellationToken ct = default)
        {
            lock (_gate)
            {
                if (_recreating) return;
                _recreating = true;
            }
            try
            {
                await DisposeCoreAsync().ConfigureAwait(false);
                await CreateAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                lock (_gate) _recreating = false;
            }
        }

        private Task EnsureBufferedDispatcherAsync()
        {
            if (_opt.Dispatch == DispatchMode.Direct) return Task.CompletedTask;

            var consumerActive = _consumerTask != null && !_consumerTask.IsCompleted;
            if (_channel != null && consumerActive) return Task.CompletedTask;

            var oldChannel = _channel;

            _cts?.Dispose();
            _cts = null;

            var fullMode = _opt.Overflow switch
            {
                OverflowMode.DropOldest => BoundedChannelFullMode.DropOldest,
                OverflowMode.Wait => BoundedChannelFullMode.Wait,
                _ => BoundedChannelFullMode.DropOldest
            };
            _channel = Channel.CreateBounded<ItemChange>(new BoundedChannelOptions(Math.Max(1, _opt.ChannelCapacity))
            {
                SingleReader = false,
                SingleWriter = false,
                FullMode = fullMode
            });
            _cts = new CancellationTokenSource();
            _consumerTask = Task.Run(() => ConsumeAsync(_cts.Token));

            if (oldChannel is not null)
            {
                try { oldChannel.Writer.TryComplete(); } catch { }
            }

            return Task.CompletedTask;
        }

        private void HookAutoResubscribe()
        {
            if (!_opt.ResubscribeOnReconnect || _autoHooked) return;
            OPCUAClientManager.Instance.Reconnected += OnManagerReconnected;
            _autoHooked = true;
        }

        private async void OnManagerReconnected()
        {
            try { await RecreateAsync().ConfigureAwait(false); }
            catch { /* swallow to avoid surfacing to event loop */ }
        }

        private void OnUaNotification(MonitoredItem monitoredItem, MonitoredItemNotificationEventArgs e)
        {
            if (e.NotificationValue is not MonitoredItemNotification n) return;

            var change = new ItemChange(
                DisplayName: monitoredItem.DisplayName ?? monitoredItem.StartNodeId?.ToString() ?? "unknown",
                Value: n.Value,
                ServerTimeUtc: DateTime.UtcNow);

            if (!_opt.FireOnBadValue && StatusCode.IsBad(change.Value.StatusCode))
                return;

            if (_opt.Dispatch == DispatchMode.Direct)
            {
                try
                {
                    OnItemChanged(change);
                    ItemChanged?.Invoke(change);
                    // Direct mode: also create a batch with single element if no merge window requested
                    if (_opt.BatchOnDirect)
                    {
                        var dict = new Dictionary<string, DataValue>(1) { [change.DisplayName] = change.Value };
                        var batch = new BatchChange(change.ServerTimeUtc, dict);
                        OnBatchChanged(batch);
                        BatchChanged?.Invoke(batch);
                    }
                }
                catch { /* protect UA callback thread */ }
            }
            else
            {
                _channel?.Writer.TryWrite(change);
            }
        }

        private async Task ConsumeAsync(CancellationToken ct)
        {
            var windowMs = Math.Max(0, _opt.MergeWindowMs);
            var maxBatch = Math.Max(1, _opt.MaxBatchSize);
            var merging = new Dictionary<string, DataValue>(64);

            while (await _channel!.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (_channel.Reader.TryRead(out var change))
                {
                    try
                    {
                        OnItemChanged(change);
                        ItemChanged?.Invoke(change);
                    }
                    catch { /* ignore handler errors */ }

                    merging[change.DisplayName] = change.Value;

                    if (windowMs == 0 || merging.Count >= maxBatch)
                    {
                        FlushBatch(merging);
                        merging.Clear();
                        continue;
                    }

                    var flushAt = DateTime.UtcNow.AddMilliseconds(windowMs);
                    while (DateTime.UtcNow < flushAt && merging.Count < maxBatch && _channel.Reader.TryRead(out var change2))
                    {
                        try
                        {
                            OnItemChanged(change2);
                            ItemChanged?.Invoke(change2);
                        }
                        catch { /* ignore */ }
                        merging[change2.DisplayName] = change2.Value;
                    }

                    FlushBatch(merging);
                    merging.Clear();
                }
            }
        }

        private void FlushBatch(Dictionary<string, DataValue> buffer)
        {
            if (buffer.Count == 0) return;
            var batch = new BatchChange(DateTime.UtcNow, new Dictionary<string, DataValue>(buffer));
            try
            {
                OnBatchChanged(batch);
                BatchChanged?.Invoke(batch);
            }
            catch { /* ignore */ }
        }

        /// <summary>Override for single-item change.</summary>
        protected virtual void OnItemChanged(ItemChange change) { }

        /// <summary>Override for merged batch change.</summary>
        protected virtual void OnBatchChanged(BatchChange batch) { }

        public async ValueTask DisposeAsync()
        {
            await DisposeCoreAsync().ConfigureAwait(false);
            if (_autoHooked)
            {
                OPCUAClientManager.Instance.Reconnected -= OnManagerReconnected;
                _autoHooked = false;
            }
        }

        private async Task DisposeCoreAsync()
        {
            // stop consumer first
            if (_cts is not null)
            {
                _cts.Cancel();
                try { if (_consumerTask is not null) await _consumerTask.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch { }
                _cts.Dispose();
                _cts = null;
                _consumerTask = null;
            }

            if (_channel is not null)
            {
                try { _channel.Writer.TryComplete(); } catch { }
                _channel = null;
            }

            // remove subscription & handlers
            var s = _session;
            var sub = _subscription;
            _subscription = null;
            _session = null;

            if (sub is not null && s is not null)
            {
                try
                {
                    foreach (var item in sub.MonitoredItems.ToArray())
                    {
                        item.Notification -= OnUaNotification;
                    }
                    s.RemoveSubscription(sub);
                    await Task.Run(() => sub.Delete(true)).ConfigureAwait(false);
                }
                catch { /* ignore */ }
                finally
                {
                    try { sub.Dispose(); } catch { }
                }
            }
        }
    }

    // ==== Options & models ====

    public sealed class UaSubscriptionOptions
    {
        public string Name { get; init; } = "UaSubscription";
        public int PublishingIntervalMs { get; init; } = 200;
        public DispatchMode Dispatch { get; init; } = DispatchMode.Buffered;
        public int MergeWindowMs { get; init; } = 100;
        public int MaxBatchSize { get; init; } = 1024;
        public int ChannelCapacity { get; init; } = 4096;
        public OverflowMode Overflow { get; init; } = OverflowMode.DropOldest;
        public bool FireOnBadValue { get; init; } = true;
        /// <summary>Also raise BatchChanged in Direct mode (batch will contain a single item).</summary>
        public bool BatchOnDirect { get; init; } = false;
        /// <summary>Auto re-subscribe when OPCUAClientManager reports Reconnected.</summary>
        public bool ResubscribeOnReconnect { get; init; } = true;
    }

    public enum DispatchMode
    {
        Direct = 0,
        Buffered = 1
    }

    public enum OverflowMode
    {
        DropOldest = 0,
        Wait = 1
    }

    public sealed record ItemChange(string DisplayName, DataValue Value, DateTime ServerTimeUtc);
    public sealed record BatchChange(DateTime ServerTimeUtc, IReadOnlyDictionary<string, DataValue> Changes);

    public sealed record MonitoredItemDefinition(
        string DisplayName,
        NodeId NodeId,
        uint AttributeId = Attributes.Value,
        int SamplingIntervalMs = -1,
        uint QueueSize = 10,
        bool DiscardOldest = true,
        MonitoringFilter? Filter = null);
}
