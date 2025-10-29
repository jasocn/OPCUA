using Opc.Ua;
using Opc.Ua.Client;

namespace IntelliData.Solutions.OPCUA
{
    /// <summary>
    /// 线程安全的 OPC UA 单例客户端管理器：
    /// - 串行化连接，避免并发“双连”
    /// - KeepAlive + SessionReconnectHandler 自动重连
    /// - 默认优先安全端点（可配置）
    /// - 跨平台证书目录（支持环境变量）
    /// - 可选用户身份（匿名/用户名口令/证书）
    /// - 保留向后兼容的 API，并新增 WithSessionAsync 便捷入口
    /// </summary>
    public sealed class OPCUAClientManager
    {
        // -------- 单例 --------
        private static readonly Lazy<OPCUAClientManager> _instance =
            new(() => new OPCUAClientManager());
        public static OPCUAClientManager Instance => _instance.Value;

        private OPCUAClientManager() { }

        // -------- 状态与并发控制 --------
        private readonly SemaphoreSlim _gate = new(1, 1);
        private ApplicationConfiguration? _config;
        private Session? _session;
        private SessionReconnectHandler? _reconnect;
        private Options _options = new();
        private string? _endpointUrl;
        private IUserIdentity? _identity;

        // 可选日志委托，便于库侧对接宿主日志（如 NLog/Serilog）
        private Action<string>? _log;
        public void SetLogger(Action<string> logger) => _log = logger;

        // ===== 新增：连接状态事件 =====
        // 说明：事件可能在后台线程触发；请在订阅端自行切换到所需上下文（例如 UI 线程）。
        public event Action? Connected;
        public event Action? Disconnected;
        public event Action? Reconnected;

        // 可选：异步触发（避免订阅者异常影响管理器），保持事件解耦
        private static void SafeRaise(Action? evt)
        {
            if (evt == null) return;
            // 异步触发，保障不会阻塞内部回调/KeepAlive线程
            try { System.Threading.ThreadPool.QueueUserWorkItem(_ => { try { evt(); } catch { /* ignore */ } }); }
            catch { /* ignore */ }
        }

        // -------- 与旧版兼容的同步方法（不鼓励在 ASP.NET 等有 SynchronizationContext 的环境使用）--------
        public bool Connect(string endpointUrl) => ConnectAsync(endpointUrl).GetAwaiter().GetResult();
        public void Disconnect() => DisconnectAsync().GetAwaiter().GetResult();

        // -------- 新版连接：可选身份与选项，默认安全端点 --------
        public async Task<bool> ConnectAsync(
            string endpointUrl,
            IUserIdentity? identity = null,
            Options? options = null,
            CancellationToken ct = default)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_session?.Connected == true) return true;

                _endpointUrl = endpointUrl;
                _identity = identity ?? new UserIdentity(new AnonymousIdentityToken());
                if (options is not null) _options = options;

                await EnsureConfigAsync().ConfigureAwait(false);

                var epCfg = EndpointConfiguration.Create(_config);
                EndpointDescription epDesc;

                if (!string.IsNullOrWhiteSpace(_options.SecurityPolicyUri) && _options.MessageSecurityMode.HasValue)
                {
                    var discovered = await DiscoverEndpointsAsync(endpointUrl).ConfigureAwait(false);
                    epDesc = SelectEndpoint(discovered, _options.SecurityPolicyUri!, _options.MessageSecurityMode.Value)
                             ?? CoreClientUtils.SelectEndpoint(_config, endpointUrl, _options.UseSecurity); // 找不到时回退
                }
                else
                {
                    epDesc = CoreClientUtils.SelectEndpoint(_config, endpointUrl, _options.UseSecurity);
                }

                var endpoint = new ConfiguredEndpoint(null, epDesc, epCfg);

                var s = await Session.Create(
                    configuration: _config,
                    endpoint: endpoint,
                    updateBeforeConnect: false,
                    checkDomain: _options.CheckDomain,
                    sessionName: _options.ApplicationName,
                    sessionTimeout: _options.SessionTimeoutMs,
                    identity: _identity,
                    preferredLocales: null
                ).ConfigureAwait(false);

                s.OperationTimeout = _options.OperationTimeoutMs;
                s.KeepAliveInterval = _options.KeepAliveIntervalMs;
                s.DeleteSubscriptionsOnClose = true;
                s.KeepAlive += OnKeepAlive;

                _session = s;

                _log?.Invoke($"[OPCUA] Connected: {endpointUrl}");
                SafeRaise(Connected);

                _log?.Invoke($"[OPCUA] Connected: {endpointUrl}");
                return true;
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[OPCUA] Connect failed: {ex.Message}");
                return false;
            }
            finally
            {
                _gate.Release();
            }
        }
        // 在类中新增：发现端点与筛选的帮助方法
        private static async Task<IList<EndpointDescription>> DiscoverEndpointsAsync(string endpointUrl)
        {
            async Task<IList<EndpointDescription>> FetchAsync(string url)
            {
                using var dc = DiscoveryClient.Create(new Uri(url));

                // 在大多数 UA-.NETStandard 版本中，这里直接返回 EndpointDescriptionCollection
                var endpoints = await dc.GetEndpointsAsync(null).ConfigureAwait(false);
                // EndpointDescriptionCollection 继承自 List<EndpointDescription>，可直接作为 IList<EndpointDescription> 返回
                return endpoints;
            }

            try
            {
                return await FetchAsync(endpointUrl).ConfigureAwait(false);
            }
            catch
            {
                var u = endpointUrl.TrimEnd('/');
                if (!u.EndsWith("/discovery", StringComparison.OrdinalIgnoreCase))
                {
                    return await FetchAsync(u + "/discovery").ConfigureAwait(false);
                }
                throw;
            }
        }


        private static EndpointDescription? SelectEndpoint(
            IEnumerable<EndpointDescription> endpoints,
            string policyUri,
            MessageSecurityMode mode)
        {
            // 先精确匹配策略与模式，若有多个，选安全级别较高者
            var exact = endpoints
                .Where(e => e.SecurityPolicyUri == policyUri && e.SecurityMode == mode)
                .OrderByDescending(e => e.SecurityLevel)
                .FirstOrDefault();

            return exact;
        }


        public async Task DisconnectAsync(CancellationToken ct = default)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var s = _session;
                _session = null;

                if (_reconnect is not null)
                {
                    try { _reconnect.Dispose(); } catch { }
                    _reconnect = null;
                }

                if (s is not null)
                {
                    s.KeepAlive -= OnKeepAlive;
                    try { await s.CloseAsync().ConfigureAwait(false); } catch { /* ignore */ }
                    s.Dispose();
                    _log?.Invoke("[OPCUA] Disconnected.");
                }
            }
            finally
            {
                _gate.Release();
                SafeRaise(Disconnected);
            }
        }

        public bool IsConnected()
        {
            var s = _session;
            return s != null && s.Connected;
        }

        /// <summary>
        /// 为兼容旧代码仍提供，但建议优先使用 WithSessionAsync 封装以避免并发/空引用问题。
        /// </summary>
        public Session? GetSession() => _session;

        /// <summary>
        /// 推荐的受控访问方式：在内部获取健康会话并执行操作。
        /// </summary>
        public async Task<T> WithSessionAsync<T>(Func<Session, Task<T>> use, CancellationToken ct = default)
        {
            var s = _session;
            if (s is null || !s.Connected)
                throw new ServiceResultException(StatusCodes.BadNotConnected, "OPC UA session is not connected.");
            return await use(s).ConfigureAwait(false);
        }

        // -------- 内部：配置/证书 --------
        private async Task EnsureConfigAsync()
        {
            if (_config != null) return;

            static string X(string p) => Environment.ExpandEnvironmentVariables(
                p.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar));

            var cfg = new ApplicationConfiguration
            {
                ApplicationName = _options.ApplicationName,
                ApplicationType = ApplicationType.Client,
                SecurityConfiguration = new SecurityConfiguration
                {
                    ApplicationCertificate = new CertificateIdentifier
                    {
                        StoreType = _options.AppCertStoreType,
                        StorePath = X(_options.AppCertStorePath),
                        SubjectName = _options.ApplicationName
                    },
                    TrustedPeerCertificates = new CertificateTrustList
                    {
                        StoreType = _options.TrustedStoreType,
                        StorePath = X(_options.TrustedStorePath)
                    },
                    AutoAcceptUntrustedCertificates = _options.AutoAcceptUntrustedCertificates,
                    RejectSHA1SignedCertificates = false,
                    AddAppCertToTrustedStore = true
                },
                ClientConfiguration = new ClientConfiguration { DefaultSessionTimeout = (int)_options.SessionTimeoutMs }
            };

            cfg.CertificateValidator.CertificateValidation += (s, e) =>
            {
                if (_options.AutoAcceptUntrustedCertificates) e.Accept = true;
            };

            await cfg.Validate(ApplicationType.Client).ConfigureAwait(false);

            // 仅当开启安全、且不是 None 策略时才要求应用证书
            bool requireAppCert =
                _options.UseSecurity &&
                !string.Equals(_options.SecurityPolicyUri, SecurityPolicies.None, StringComparison.OrdinalIgnoreCase) &&
                _options.MessageSecurityMode != MessageSecurityMode.None;

            if (requireAppCert)
            {
                var appCert = await cfg.SecurityConfiguration.ApplicationCertificate.Find(true).ConfigureAwait(false);
                if (appCert is null)
                    throw new InvalidOperationException("OPC UA application certificate is missing.");
            }

            _config = cfg;
        }

        // -------- 内部：KeepAlive + 自动重连 --------
        private void OnKeepAlive(ISession sender, KeepAliveEventArgs e)
        {
            if (!ServiceResult.IsBad(e.Status)) return;

            if (_reconnect == null && sender is Session s)
            {
                try
                {
                    _reconnect = new SessionReconnectHandler();
                    _reconnect.BeginReconnect(s, _options.ReconnectPeriodMs, OnReconnectComplete);
                    _log?.Invoke($"[OPCUA] KeepAlive bad ({e.Status}); start reconnect...");
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"[OPCUA] BeginReconnect failed: {ex.Message}");
                    try { _reconnect?.Dispose(); } catch { }
                    _reconnect = null;
                }
            }
        }

        private void OnReconnectComplete(object? sender, EventArgs e)
        {
            if (sender != _reconnect) return;

            var handler = _reconnect!;
            _reconnect = null;

            if (handler.Session is Session newSession)
            {
                newSession.KeepAlive -= OnKeepAlive;
                newSession.KeepAlive += OnKeepAlive;
                _session = newSession;
                _log?.Invoke("[OPCUA] Reconnected successfully.");
                SafeRaise(Reconnected);   // ★ 通知上层：可重建订阅
            }

            handler.Dispose();
        }
    }
}
