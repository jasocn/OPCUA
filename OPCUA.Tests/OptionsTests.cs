using IntelliData.Solutions.OPCUA;
using Opc.Ua;
using Xunit;

namespace OPCUA.Tests
{
    public class OptionsTests
    {
        [Fact]
        public void Defaults_AreExpected()
        {
            var o = new Options();
            Assert.Equal("IntelliData.OPCUA.Client", o.ApplicationName);
            Assert.False(o.UseSecurity);
            Assert.False(o.AutoAcceptUntrustedCertificates);
            Assert.False(o.CheckDomain);
            Assert.Equal("Directory", o.AppCertStoreType);
            Assert.Equal("%CommonApplicationData%/OPC Foundation/CertificateStores/MachineDefault", o.AppCertStorePath);
            Assert.Equal("Directory", o.TrustedStoreType);
            Assert.Equal("%CommonApplicationData%/OPC Foundation/CertificateStores/UA Applications", o.TrustedStorePath);
            Assert.Equal((uint)60000, o.SessionTimeoutMs);
            Assert.Equal(10000, o.OperationTimeoutMs);
            Assert.Equal(5000, o.KeepAliveIntervalMs);
            Assert.Equal(10000, o.ReconnectPeriodMs);
            Assert.Null(o.SecurityPolicyUri);
            Assert.Null(o.MessageSecurityMode);
        }
    }
}

