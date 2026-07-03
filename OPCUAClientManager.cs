using Opc.Ua;
using Opc.Ua.Client;

namespace IntelliData.Solutions.OPCUA
{
    /// <summary>
    /// 线程安全的 OPC UA 单例客户端管理器（风格与 S7Core.PLCManager 保持一致）：
    /// - 通过 SetXxx() 方法配置连接参数（替代 Options 对象）
    /// - KeepAlive + SessionReconnectHandler 自动重连
    /// - ConnectionChanged 事件<bool> 通知连接状态变化（去重后触发）
    /// - 提供同步 WithSession / 异步 WithSessionAsync 受控访问入口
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
        private IUserIdentity? _identity;

        // -------- 连接参数（由 SetXxx 配置）--------
        private string? _endpointUrl;
        private string _applicationName = "IntelliData.OPCUA.Client";
        private bool _useSecurity = false;
        private bool _autoAcceptUntrustedCertificates = false;
        private bool _checkDomain = false;

        private string _appCertStoreType = "Directory";
        private string _appCertStorePath = "%CommonApplicationData%/OPC Foundation/CertificateStores/MachineDefault";
        private string _trustedStoreType = "Directory";
        private string _trustedStorePath = "%CommonApplicationData%/OPC Foundation/CertificateStores/UA Applications";

        private uint _sessionTimeoutMs = 60_000;
        private int _operationTimeoutMs = 10_000;
        private int _keepAliveIntervalMs = 5_000;
        private int _reconnectPeriodMs = 10_000;

        private string? _securityPolicyUri; // e.g. SecurityPolicies.Basic256Sha256
        private MessageSecurityMode? _messageSecurityMode; // e.g. SignAndEncrypt

        // 可选日志委托，便于库侧对接宿主日志（如 NLog/Serilog）
        private Action<string>? _log;
        public void SetLogger(Action<string> logger) => _log = logger;

        // -------- 连接状态事件（去重触发）--------
        public event Action<bool>? ConnectionChanged;
        private bool _lastConnectedState = false;

        // -------- 配置方法（风格对齐 PLCManager.SetXxx）--------
        public void SetEndpoint(string endpointUrl) => _endpointUrl = endpointUrl;

        public void SetIdentity(IUserIdentity identity) => _identity = identity;

        public void SetApplicationName(string applicationName)
        {
            if (!string.IsNullOrWhiteSpace(applicationName))
                _applicationName = applicationName;
        }

        public void SetSecurity(
            bool useSecurity,
            bool autoAcceptUntrustedCertificates = false,
            bool checkDomain = false,
            string? securityPolicyUri = null,
            MessageSecurityMode? messageSecurityMode = null)
        {
            _useSecurity = useSecurity;
            _autoAcceptUntrustedCertificates = autoAcceptUntrustedCertificates;
            _checkDomain = checkDomain;
            _securityPolicyUri = securityPolicyUri;
            _messageSecurityMode = messageSecurityMode;
        }

        public void SetCertificateStores(
            string appCertStorePath,
            string trustedStorePath,
            string appCertStoreType = "Directory",
            string trustedStoreType = "Directory")
        {
            _appCertStorePath = appCertStorePath;
            _trustedStorePath = trustedStorePath;
            _appCertStoreType = appCertStoreType;
            _trustedStoreType = trustedStoreType;
        }

        public void SetTimeouts(
            uint? sessionTimeoutMs = null,
            int? operationTimeoutMs = null,
            int? keepAliveIntervalMs = null,
            int? reconnectPeriodMs = null)
        {
            if (sessionTimeoutMs.HasValue) _sessionTimeoutMs = sessionTimeoutMs.Value;
            if (operationTimeoutMs.HasValue) _operationTimeoutMs = operationTimeoutMs.Value;
            if (keepAliveIntervalMs.HasValue) _keepAliveIntervalMs = keepAliveIntervalMs.Value;
            if (reconnectPeriodMs.HasValue) _reconnectPeriodMs = reconnectPeriodMs.Value;
        }

        // -------- 与旧代码兼容的同步方法（不鼓励在有 SynchronizationContext 的环境使用）--------
        public bool Connect() => ConnectAsync().GetAwaiter().GetResult();
        public bool Connect(string endpointUrl)
        {
            SetEndpoint(endpointUrl);
            return Connect();
        }
        public void Disconnect() => DisconnectAsync().GetAwaiter().GetResult();

        // -------- 连接：连接参数取自 SetXxx 配置 --------
        public async Task<bool> ConnectAsync(CancellationToken ct = default)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_session?.Connected == true)
                {
                    UpdateConnectionStatus(true);
                    return true;
                }

                if (string.IsNullOrWhiteSpace(_endpointUrl))
                    throw new InvalidOperationException("OPC UA endpoint is not set. Call SetEndpoint first.");

                _identity ??= new UserIdentity(new AnonymousIdentityToken());

                await EnsureConfigAsync().ConfigureAwait(false);

                var epCfg = EndpointConfiguration.Create(_config);
                EndpointDescription epDesc;

                if (!string.IsNullOrWhiteSpace(_securityPolicyUri) && _messageSecurityMode.HasValue)
                {
                    var discovered = await DiscoverEndpointsAsync(_endpointUrl!).ConfigureAwait(false);
                    epDesc = SelectEndpoint(discovered, _securityPolicyUri!, _messageSecurityMode.Value)
                             ?? CoreClientUtils.SelectEndpoint(_config, _endpointUrl!, _useSecurity); // 找不到时回退
                }
                else
                {
                    epDesc = CoreClientUtils.SelectEndpoint(_config, _endpointUrl!, _useSecurity);
                }

                var endpoint = new ConfiguredEndpoint(null, epDesc, epCfg);

                var s = await Session.Create(
                    configuration: _config,
                    endpoint: endpoint,
                    updateBeforeConnect: false,
                    checkDomain: _checkDomain,
                    sessionName: _applicationName,
                    sessionTimeout: _sessionTimeoutMs,
                    identity: _identity,
                    preferredLocales: null
                ).ConfigureAwait(false);

                s.OperationTimeout = _operationTimeoutMs;
                s.KeepAliveInterval = _keepAliveIntervalMs;
                s.DeleteSubscriptionsOnClose = true;
                s.KeepAlive += OnKeepAlive;

                _session = s;

                _log?.Invoke($"[OPCUA] Connected: {_endpointUrl}");
                UpdateConnectionStatus(true);
                return true;
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[OPCUA] Connect failed: {ex.Message}");
                UpdateConnectionStatus(false);
                return false;
            }
            finally
            {
                _gate.Release();
            }
        }

        // 发现端点与筛选的帮助方法
        private static async Task<IList<EndpointDescription>> DiscoverEndpointsAsync(string endpointUrl)
        {
            async Task<IList<EndpointDescription>> FetchAsync(string url)
            {
                using var dc = DiscoveryClient.Create(new Uri(url));
                var endpoints = await dc.GetEndpointsAsync(null).ConfigureAwait(false);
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
                UpdateConnectionStatus(false);
            }
        }

        public bool IsConnected()
        {
            var s = _session;
            return s != null && s.Connected;
        }

        /// <summary>
        /// 确保会话已连接；未连接时尝试重连（风格对齐 PLCManager.EnsureConnected）。
        /// </summary>
        public async Task<bool> EnsureConnectedAsync(CancellationToken ct = default)
        {
            if (IsConnected()) return true;
            return await ConnectAsync(ct).ConfigureAwait(false);
        }

        public bool EnsureConnected() => EnsureConnectedAsync().GetAwaiter().GetResult();

        /// <summary>
        /// 为兼容旧代码仍提供，但建议优先使用 WithSession / WithSessionAsync 封装以避免并发/空引用问题。
        /// </summary>
        public Session? GetSession() => _session;

        /// <summary>
        /// 推荐的受控访问方式（异步）：在内部确保健康会话并执行操作。
        /// </summary>
        public async Task<T> WithSessionAsync<T>(Func<Session, Task<T>> use, CancellationToken ct = default)
        {
            if (!await EnsureConnectedAsync(ct).ConfigureAwait(false))
                throw new ServiceResultException(StatusCodes.BadNotConnected, "OPC UA session is not connected.");

            var s = _session;
            if (s is null || !s.Connected)
                throw new ServiceResultException(StatusCodes.BadNotConnected, "OPC UA session is not connected.");

            return await use(s).ConfigureAwait(false);
        }

        /// <summary>
        /// 受控访问方式（同步，风格对齐 PLCManager.ExecuteThreadSafe）：
        /// 未连接时尝试重连，操作失败时更新连接状态。
        /// </summary>
        public T WithSession<T>(Func<Session, T> func)
        {
            if (!EnsureConnected())
                throw new InvalidOperationException("OPC UA session is not connected or reconnect failed.");

            var s = _session;
            if (s is null || !s.Connected)
                throw new InvalidOperationException("OPC UA session is not connected or reconnect failed.");

            try
            {
                return func(s);
            }
            catch (OpcDataException)
            {
                throw;
            }
            catch (Exception ex)
            {
                UpdateConnectionStatus(false);
                throw new InvalidOperationException("OPC UA operation failed: " + ex.Message, ex);
            }
        }

        public void WithSession(Action<Session> action)
        {
            WithSession(s =>
            {
                action(s);
                return true;
            });
        }

        // -------- 内部：配置/证书 --------
        private async Task EnsureConfigAsync()
        {
            if (_config != null) return;

            static string X(string p) => Environment.ExpandEnvironmentVariables(
                p.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar));

            var cfg = new ApplicationConfiguration
            {
                ApplicationName = _applicationName,
                ApplicationType = ApplicationType.Client,
                SecurityConfiguration = new SecurityConfiguration
                {
                    ApplicationCertificate = new CertificateIdentifier
                    {
                        StoreType = _appCertStoreType,
                        StorePath = X(_appCertStorePath),
                        SubjectName = _applicationName
                    },
                    TrustedPeerCertificates = new CertificateTrustList
                    {
                        StoreType = _trustedStoreType,
                        StorePath = X(_trustedStorePath)
                    },
                    AutoAcceptUntrustedCertificates = _autoAcceptUntrustedCertificates,
                    RejectSHA1SignedCertificates = false,
                    AddAppCertToTrustedStore = true
                },
                ClientConfiguration = new ClientConfiguration { DefaultSessionTimeout = (int)_sessionTimeoutMs }
            };

            cfg.CertificateValidator.CertificateValidation += (s, e) =>
            {
                if (_autoAcceptUntrustedCertificates) e.Accept = true;
            };

            await cfg.Validate(ApplicationType.Client).ConfigureAwait(false);

            // 仅当开启安全、且不是 None 策略时才要求应用证书
            bool requireAppCert =
                _useSecurity &&
                !string.Equals(_securityPolicyUri, SecurityPolicies.None, StringComparison.OrdinalIgnoreCase) &&
                _messageSecurityMode != MessageSecurityMode.None;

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

            UpdateConnectionStatus(false);

            if (_reconnect == null && sender is Session s)
            {
                try
                {
                    _reconnect = new SessionReconnectHandler();
                    _reconnect.BeginReconnect(s, _reconnectPeriodMs, OnReconnectComplete);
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
                UpdateConnectionStatus(true);   // 通知上层：连接已恢复
            }

            handler.Dispose();
        }

        private void UpdateConnectionStatus(bool isConnected)
        {
            if (_lastConnectedState != isConnected)
            {
                _lastConnectedState = isConnected;
                var evt = ConnectionChanged;
                if (evt == null) return;
                // 异步触发，保证不会阻塞内部回调/KeepAlive 线程
                try { ThreadPool.QueueUserWorkItem(_ => { try { evt(isConnected); } catch { /* ignore */ } }); }
                catch { /* ignore */ }
            }
        }
    }
}
