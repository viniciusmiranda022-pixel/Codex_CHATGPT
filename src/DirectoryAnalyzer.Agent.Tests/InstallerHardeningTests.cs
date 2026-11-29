using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DirectoryAnalyzer.Agent.Broker;
using DirectoryAnalyzer.Agent.Contracts.Services;
using DirectoryAnalyzer.Agent.Setup;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DirectoryAnalyzer.Agent.Tests
{
    /// <summary>
    /// Revisão da #50 (issue #48, comentário 7230142821): regra de firewall homônima preservada, URL do
    /// Broker recusada localmente e configuração legada fora da pasta protegida ignorada. Dados sintéticos.
    /// </summary>
    [TestClass]
    public class InstallerHardeningTests
    {
        // ---------- BrokerUrl ----------

        [DataTestMethod]
        [DataRow("https://broker.example/agent-hub")]
        [DataRow("https://broker.example:8443/agent-hub")]
        [DataRow("HTTPS://BROKER.EXAMPLE/agent-hub")]
        public void BrokerUrl_AbsoluteHttps_IsAccepted(string url)
        {
            Assert.IsTrue(BrokerEndpointPolicy.TryValidate(url, out var uri, out var error), error);
            Assert.AreEqual("https", uri.Scheme);
        }

        [DataTestMethod]
        [DataRow(null)]
        [DataRow("")]
        [DataRow("https://")]
        [DataRow("https:///agent-hub")]
        [DataRow("https:/broker.example/agent-hub")]
        [DataRow("https//broker.example/agent-hub")]
        [DataRow("http://broker.example/agent-hub")]
        [DataRow("wss://broker.example/agent-hub")]
        [DataRow("/agent-hub")]
        [DataRow("https://broker example/agent-hub")]
        [DataRow(" https://broker.example/agent-hub")]
        [DataRow("https://usuario:senha@broker.example/agent-hub")]
        [DataRow("https://broker.example/agent-hub?redirect=http://outro.example")]
        [DataRow("https://broker.example/agent-hub#x")]
        public void BrokerUrl_Invalid_IsRefusedBeforeAnyConnection(string url)
        {
            var factoryCalls = 0;
            Assert.IsFalse(BrokerEndpointPolicy.TryValidate(url, out _, out var error));
            Assert.IsFalse(string.IsNullOrEmpty(error));
            Assert.ThrowsException<InvalidBrokerEndpointException>(() =>
                BrokerEndpointPolicy.CreateConnection(url, uri => { factoryCalls++; return uri; }));
            Assert.AreEqual(0, factoryCalls, "Nenhuma conexão pode ser construída com endereço inválido.");
        }

        [TestMethod]
        public void BrokerUrl_Valid_ReachesTheConnectionFactoryOnce()
        {
            var seen = new List<Uri>();
            BrokerEndpointPolicy.CreateConnection("https://broker.example/agent-hub", uri => { seen.Add(uri); return uri; });
            Assert.AreEqual(1, seen.Count);
            Assert.AreEqual("broker.example", seen[0].Host);
        }

        // ---------- Firewall da 1.0.0.0 ----------

        private static FirewallRuleInfo LegacyRule(string port) => new FirewallRuleInfo
        {
            // Forma criada por: netsh advfirewall firewall add rule name="DirectoryAnalyzer Agent" dir=in action=allow protocol=TCP localport=PORT
            Name = LegacyFirewallCleanup.LegacyRuleName,
            Direction = FirewallRuleInfo.DirectionInbound,
            Action = FirewallRuleInfo.ActionAllow,
            Protocol = FirewallRuleInfo.ProtocolTcp,
            LocalPorts = port,
            RemotePorts = "*",
            LocalAddresses = "*",
            RemoteAddresses = "*",
            Profiles = FirewallRuleInfo.AllProfiles
        };

        [DataTestMethod]
        [DataRow("https://+:8443/agent/", 8443)]
        [DataRow("https://+:9443/agent/", 9443)]
        [DataRow("https://+:1/agent/", 1)]
        [DataRow("https://+:65535/agent/", 65535)]
        public void LegacyBindPrefix_YieldsThePort(string bindPrefix, int expected)
        {
            Assert.IsTrue(LegacyFirewallCleanup.TryParseLegacyPort(bindPrefix, out var port));
            Assert.AreEqual(expected, port);
        }

        [DataTestMethod]
        [DataRow(null)]
        [DataRow("")]
        [DataRow("https://+:0/agent/")]
        [DataRow("https://+:65536/agent/")]
        [DataRow("https://+:8443/outro/")]
        [DataRow("https://*:8443/agent/")]
        [DataRow("https://+:8443/agent/\" --x")]
        [DataRow("https://+:٨٤٤٣/agent/")]
        public void LegacyBindPrefix_Uncertain_IsRejected(string bindPrefix)
        {
            Assert.IsFalse(LegacyFirewallCleanup.TryParseLegacyPort(bindPrefix, out _));
        }

        [TestMethod]
        public void Upgrade_RemovesOnlyTheLegacyRule_WithCustomPort_AndPreservesHomonyms()
        {
            var legacy = LegacyRule("9443");
            var networkTeam = LegacyRule("9443");
            networkTeam.Grouping = "Equipe de Rede";
            var otherPort = LegacyRule("8443");
            var withProgram = LegacyRule("9443");
            withProgram.ApplicationName = @"C:\Ferramentas\monitor.exe";
            var restricted = LegacyRule("9443");
            restricted.RemoteAddresses = "10.0.0.0/255.0.0.0";
            var outbound = LegacyRule("9443");
            outbound.Direction = 2;
            var store = new FakeStore(legacy, networkTeam, otherPort, withProgram, restricted, outbound);

            var report = LegacyFirewallCleanup.Run("https://+:9443/agent/", store);

            CollectionAssert.AreEqual(new[] { legacy }, store.Removed);
            Assert.AreEqual(5, store.Rules.Count);
            Assert.AreEqual(5, report.Preserved.Count);
            Assert.IsTrue(report.PendingReview);
            Assert.AreEqual(3, report.ExitCode);
            Assert.IsTrue(report.Preserved.Any(p => p.Contains("pertence a um grupo")));
            Assert.IsTrue(report.Preserved.Any(p => p.Contains("porta local 8443 diferente")));
        }

        [TestMethod]
        public void Upgrade_WithOnlyTheLegacyRule_RemovesItWithoutPending()
        {
            var store = new FakeStore(LegacyRule("8443"));
            var report = LegacyFirewallCleanup.Run("https://+:8443/agent/", store);

            Assert.AreEqual(0, store.Rules.Count);
            Assert.IsFalse(report.PendingReview);
            Assert.AreEqual(0, report.ExitCode);
        }

        [TestMethod]
        public void UncertainOrigin_PreservesEveryHomonym_AndReportsPending()
        {
            var store = new FakeStore(LegacyRule("8443"));
            var report = LegacyFirewallCleanup.Run(null, store);

            Assert.AreEqual(0, store.Removed.Count);
            Assert.AreEqual(1, store.Rules.Count);
            Assert.IsTrue(report.PendingReview);
            StringAssert.Contains(report.Preserved.Single(), "origem incerta");
        }

        [TestMethod]
        public void HomonymOnAnotherPort_IsPreservedEvenIfIdenticalOtherwise()
        {
            var store = new FakeStore(LegacyRule("8443"));
            LegacyFirewallCleanup.Run("https://+:9443/agent/", store);
            Assert.AreEqual(1, store.Rules.Count);
        }

        // ---------- Configuração legada ----------

        [TestMethod]
        public void LegacyConfig_OutsideTheProtectedFolder_IsIgnoredAndNotCopied()
        {
            var root = Path.Combine(Path.GetTempPath(), "da-legacy-" + Guid.NewGuid().ToString("N"));
            var baseDir = Path.Combine(root, "ProgramFiles");
            try
            {
                var policy = new PathPolicy(Path.Combine(root, "ProgramData"), baseDir);
                Directory.CreateDirectory(Path.GetDirectoryName(policy.LegacyAgentConfigPath));
                Directory.CreateDirectory(baseDir);
                File.WriteAllText(policy.LegacyAgentConfigPath, "{\"Domain\":\"plantado.example\"}");

                var result = new ConfigurationResolver(policy).ResolveAgentConfig(allowLegacyMigration: false);

                Assert.AreEqual(policy.ProgramDataAgentConfigPath, result.SelectedPath);
                Assert.AreEqual(MigrationStatus.LegacyIgnored, result.MigrationStatus);
                Assert.IsFalse(File.Exists(policy.ProgramDataAgentConfigPath), "O agente não copia a configuração legada.");
                StringAssert.Contains(result.MigrationDetails, "not protected by the installer");

                // O comportamento anterior (AgentService) continua disponível pelo overload padrão.
                var legacy = new ConfigurationResolver(policy).ResolveAgentConfig();
                Assert.AreEqual(MigrationStatus.Migrated, legacy.MigrationStatus);
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }
        }

        private sealed class FakeStore : IFirewallRuleStore
        {
            public FakeStore(params FirewallRuleInfo[] rules) => Rules = rules.ToList();

            public List<FirewallRuleInfo> Rules { get; }
            public List<FirewallRuleInfo> Removed { get; } = new List<FirewallRuleInfo>();

            public IReadOnlyList<FirewallRuleInfo> FindByName(string name) => Rules.Where(r => r.Name == name).ToList();

            public void Remove(FirewallRuleInfo rule)
            {
                Assert.IsTrue(Rules.Remove(rule));
                Removed.Add(rule);
            }
        }
    }
}
