namespace IntelliData.Solutions.OPCUA
{
    public sealed class NodePoint
    {
        public string Key { get; }
        public string NodeId { get; }
        public Func<object?, object> Parse { get; }

        public NodePoint(string key, string nodeId, Func<object?, object> parse)
        {
            Key = key ?? throw new ArgumentNullException(nameof(key));
            NodeId = nodeId ?? throw new ArgumentNullException(nameof(nodeId));
            Parse = parse ?? throw new ArgumentNullException(nameof(parse));
        }
    }

    /// <summary>
    /// 多节点轮询监控基类（风格与 S7Core.MultiDataMonitor 保持一致）：
    /// - 监控的节点在构造时传入
    /// - 值变化通过模板方法 ValueChangeSubscription 回调
    /// - 单点失败不会影响其它点位
    /// </summary>
    public abstract class MultiNodeMonitor
    {
        private readonly List<NodePoint> _points;

        private CancellationTokenSource? cancellationTokenSource;
        private Task? _loopTask;

        private event Action<string, object>? ValueChanged;

        /// <summary>
        /// 是否在值未变化时跳过通知，默认为 true。
        /// </summary>
        public bool IgnoreSameValue { get; set; } = true;

        /// <summary>
        /// 监控过程中出现异常时触发（外部订阅，停止监控时不会被清空）。
        /// </summary>
        public event Action<Exception>? OnError;

        protected MultiNodeMonitor(IEnumerable<NodePoint> points)
        {
            _points = points?.ToList() ?? new List<NodePoint>();
        }

        /// <summary>
        /// 某个监控点的值发生变化时触发的回调，由子类实现
        /// </summary>
        protected abstract void ValueChangeSubscription(string key, object value);

        public void StartMonitoring(int intervalMs = 1000, bool firstValue = true)
        {
            if (_loopTask is { IsCompleted: false })
                throw new InvalidOperationException("Monitoring is already running. Call StopMonitoring first.");

            cancellationTokenSource = new CancellationTokenSource();
            var token = cancellationTokenSource.Token;

            // 先解绑再绑定，避免重复 StartMonitoring 造成回调被多次触发
            ValueChanged -= ValueChangeSubscription;
            ValueChanged += ValueChangeSubscription;

            var points = _points.ToList();

            _loopTask = Task.Run(async () =>
            {
                var lastValues = new Dictionary<string, object>();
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

                        foreach (var point in points)
                        {
                            object currentValue;
                            try
                            {
                                object? rawData = OPCUADataAccess.ReadValue(point.NodeId);
                                currentValue = point.Parse(rawData);
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch (Exception ex)
                            {
                                // 单个点位失败不影响其它点位
                                OnError?.Invoke(new OpcDataException($"[Monitor:{point.Key}] {ex.Message}", ex));
                                continue;
                            }

                            bool known = lastValues.TryGetValue(point.Key, out var prev);
                            bool changed = !known || !Equals(prev, currentValue);
                            lastValues[point.Key] = currentValue;

                            if (isFirst || !IgnoreSameValue || changed)
                            {
                                // 只推送发生变化的点位，按 Key 回调（与 SingleNodeMonitor 一致）
                                ValueChanged?.Invoke(point.Key, currentValue);
                            }
                        }

                        isFirst = false;
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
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

        /// <summary>
        /// 取消监控循环并等待其真正退出，避免停止后任务仍在后台运行。
        /// </summary>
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
