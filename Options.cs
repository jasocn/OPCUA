using Opc.Ua;

namespace IntelliData.Solutions.OPCUA
{
    public sealed class Options
    {
        public string ApplicationName { get; init; } = "IntelliData.OPCUA.Client";
        public bool UseSecurity { get; init; } = false;
        public bool AutoAcceptUntrustedCertificates { get; init; } = false;
        public bool CheckDomain { get; init; } = false;

        public string AppCertStoreType { get; init; } = "Directory";
        public string AppCertStorePath { get; init; } =
            "%CommonApplicationData%/OPC Foundation/CertificateStores/MachineDefault";
        public string TrustedStoreType { get; init; } = "Directory";
        public string TrustedStorePath { get; init; } =
            "%CommonApplicationData%/OPC Foundation/CertificateStores/UA Applications";

        public uint SessionTimeoutMs { get; init; } = 60_000;
        public int OperationTimeoutMs { get; init; } = 10_000;
        public int KeepAliveIntervalMs { get; init; } = 5_000;
        public int ReconnectPeriodMs { get; init; } = 10_000;

        // 可选强制安全策略（如需与现场要求精确对齐）
        public string? SecurityPolicyUri { get; init; } = null; // e.g. SecurityPolicies.Basic256Sha256
        public MessageSecurityMode? MessageSecurityMode { get; init; } = null; // e.g. SignAndEncrypt
    }
}
