namespace IntelliData.Solutions.OPCUA
{
    /// <summary>
    /// 单节点轮询监控基类（风格与 S7Core.SingleDataMonitor 保持一致）：
    /// - 监控的节点在构造时传入
    /// - 使用 PeriodicTimer 周期轮询，值变化时通过模板方法 ValueChangeSubscription 回调
    /// - 原始值解析由子类通过 ParseData 实现
    /// - 监控过程中的异常通过 OnError 事件对外通知（停止监控时不会清空）
    /// </summary>
    public abstract class SingleNodeMonitor
    {
        private readonly string nodeId;

        private CancellationTokenSource? cancellationTokenSource;
        private Task? _loopTask;
        private event Action<string, object>? ValueChanged;

        public string? TagKey { get; private set; }

        public event Action<Exception>? OnError;

        protected SingleNodeMonitor(string nodeId)
        {
            this.nodeId = nodeId ?? throw new ArgumentNullException(nameof(nodeId));
        }

        /// <summary>
        /// 数据解析逻辑，由子类实现（raw 为 OPC UA 节点读取到的原始值）。
        /// </summary>
        protected abstract object ParseData(object? rawData);

        /// <summary>
        /// 值变化时触发的回调，由子类实现
        /// </summary>
        protected abstract void ValueChangeSubscription(string key, object value);

        public void StartMonitoring(string key, int intervalMs = 1000, bool firstValue = true)
        {
            if (_loopTask is { IsCompleted: false })
                throw new InvalidOperationException("Monitoring is already running. Call StopMonitoring first.");

            TagKey = key;
            cancellationTokenSource = new CancellationTokenSource();
            var token = cancellationTokenSource.Token;

            // 先解绑再绑定，避免重复 StartMonitoring 造成回调被多次触发
            ValueChanged -= ValueChangeSubscription;
            ValueChanged += ValueChangeSubscription;

            _loopTask = Task.Run(async () =>
            {
                object? lastValue = null;
                bool isFirst = firstValue;
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(intervalMs > 0 ? intervalMs : 1000));

                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        if (!await OPCUAClientManager.Instance.EnsureConnectedAsync(token).ConfigureAwait(false))
                        {
                            OnError?.Invoke(new Exception("OPC UA not connected."));
                            if (!await timer.WaitForNextTickAsync(token).ConfigureAwait(false)) break;
                            continue;
                        }

                        object? rawData = OPCUADataAccess.ReadValue(nodeId);
                        object currentValue = ParseData(rawData);

                        if (isFirst || !Equals(currentValue, lastValue))
                        {
                            isFirst = false;
                            lastValue = currentValue;
                            ValueChanged?.Invoke(key, currentValue);
                        }
                    }
                    catch (OperationCanceledException) { break; }
                    catch (Exception ex)
                    {
                        OnError?.Invoke(ex);
                    }

                    try
                    {
                        if (!await timer.WaitForNextTickAsync(token).ConfigureAwait(false)) break;
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }, token);
        }

        public void StopMonitoring()
        {
            StopMonitoringAsync().GetAwaiter().GetResult();
        }

        public async Task StopMonitoringAsync()
        {
            var cts = cancellationTokenSource;
            var loop = _loopTask;
            cts?.Cancel();
            if (loop is not null)
            {
                try { await loop.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch { }
            }
            _loopTask = null;
            cancellationTokenSource = null;
            cts?.Dispose();

            ValueChanged -= ValueChangeSubscription;
        }
    }
}
