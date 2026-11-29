using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace DirectoryAnalyzer.Agent.Setup
{
    /// <summary>Regra de firewall como lida da API do Windows (INetFwRule), sem depender de COM.</summary>
    public sealed class FirewallRuleInfo
    {
        public const int DirectionInbound = 1;
        public const int ActionAllow = 1;
        public const int ProtocolTcp = 6;
        public const int AllProfiles = 0x7FFFFFFF;

        public string Name { get; set; }
        public int Direction { get; set; }
        public int Action { get; set; }
        public int Protocol { get; set; }
        public string LocalPorts { get; set; }
        public string RemotePorts { get; set; }
        public string LocalAddresses { get; set; }
        public string RemoteAddresses { get; set; }
        public string ApplicationName { get; set; }
        public string ServiceName { get; set; }
        public string Grouping { get; set; }
        public string Description { get; set; }
        public int Profiles { get; set; }

        /// <summary>Objeto nativo (INetFwRule) para a remoção; não usado na classificação.</summary>
        public object Handle { get; set; }

        public override string ToString()
            => $"'{Name}' dir={Direction} action={Action} protocol={Protocol} localport={LocalPorts} program={ApplicationName ?? "-"} service={ServiceName ?? "-"} group={Grouping ?? "-"}";
    }

    public interface IFirewallRuleStore
    {
        IReadOnlyList<FirewallRuleInfo> FindByName(string name);

        /// <summary>Remove exatamente esta regra (não todas as homônimas).</summary>
        void Remove(FirewallRuleInfo rule);
    }

    public sealed class LegacyCleanupReport
    {
        public List<FirewallRuleInfo> Removed { get; } = new List<FirewallRuleInfo>();
        public List<string> Preserved { get; } = new List<string>();
        public List<string> Messages { get; } = new List<string>();

        /// <summary>Há regra homônima preservada ou origem incerta: o administrador precisa conferir.</summary>
        public bool PendingReview { get; set; }

        public int ExitCode => PendingReview ? 3 : 0;
    }

    /// <summary>
    /// Remove, numa atualização da 1.0.0.0, somente a regra de entrada que aquela versão criou com
    /// <c>netsh advfirewall firewall add rule name="DirectoryAnalyzer Agent" dir=in action=allow protocol=TCP localport=[LISTENPORT]</c>.
    /// A porta vem do BindPrefix gravado pela 1.0.0.0 (https://+:PORT/agent/), inclusive porta personalizada.
    /// Qualquer regra homônima com outra porta, programa, serviço, grupo, descrição, endereços ou perfis
    /// é preservada e informada. Se a porta não puder ser determinada, nada é removido.
    /// </summary>
    public static class LegacyFirewallCleanup
    {
        public const string LegacyRuleName = "DirectoryAnalyzer Agent";
        private static readonly Regex LegacyBindPrefix = new Regex(@"^https://\+:(?<port>[0-9]{1,5})/agent/$", RegexOptions.CultureInvariant);

        public static bool TryParseLegacyPort(string bindPrefix, out int port)
        {
            port = 0;
            if (string.IsNullOrEmpty(bindPrefix))
            {
                return false;
            }

            var match = LegacyBindPrefix.Match(bindPrefix);
            return match.Success
                && int.TryParse(match.Groups["port"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out port)
                && port >= 1 && port <= 65535;
        }

        /// <summary>null quando a regra tem exatamente a forma criada pela 1.0.0.0 nesta porta; senão, o motivo.</summary>
        public static string WhyNotLegacy(FirewallRuleInfo rule, int legacyPort)
        {
            if (rule == null) return "regra nula";
            if (!string.Equals(rule.Name, LegacyRuleName, StringComparison.Ordinal)) return "nome diferente";
            if (rule.Direction != FirewallRuleInfo.DirectionInbound) return "não é de entrada";
            if (rule.Action != FirewallRuleInfo.ActionAllow) return "ação diferente de allow";
            if (rule.Protocol != FirewallRuleInfo.ProtocolTcp) return "protocolo diferente de TCP";
            if (!string.Equals(rule.LocalPorts, legacyPort.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)) return $"porta local {rule.LocalPorts} diferente da porta da 1.0.0.0 ({legacyPort})";
            if (!IsAny(rule.RemotePorts)) return "porta remota restrita";
            if (!IsAny(rule.LocalAddresses) || !IsAny(rule.RemoteAddresses)) return "endereços restritos";
            if (!string.IsNullOrEmpty(rule.ApplicationName)) return "vinculada a programa";
            if (!string.IsNullOrEmpty(rule.ServiceName)) return "vinculada a serviço";
            if (!string.IsNullOrEmpty(rule.Grouping)) return "pertence a um grupo";
            if (!string.IsNullOrEmpty(rule.Description)) return "tem descrição";
            if (rule.Profiles != FirewallRuleInfo.AllProfiles) return "perfis restritos";
            return null;
        }

        public static LegacyCleanupReport Run(string legacyBindPrefix, IFirewallRuleStore store)
        {
            if (store == null) throw new ArgumentNullException(nameof(store));
            var report = new LegacyCleanupReport();

            if (!TryParseLegacyPort(legacyBindPrefix, out var port))
            {
                var homonyms = store.FindByName(LegacyRuleName);
                report.PendingReview = homonyms.Count > 0;
                report.Messages.Add("BindPrefix da 1.0.0.0 ausente ou fora do formato https://+:PORTA/agent/; nenhuma regra removida.");
                foreach (var rule in homonyms)
                {
                    report.Preserved.Add($"{rule} — origem incerta");
                }

                return report;
            }

            foreach (var rule in store.FindByName(LegacyRuleName).ToList())
            {
                var reason = WhyNotLegacy(rule, port);
                if (reason != null)
                {
                    report.Preserved.Add($"{rule} — {reason}");
                    report.PendingReview = true;
                    continue;
                }

                store.Remove(rule);
                report.Removed.Add(rule);
            }

            report.Messages.Add($"Porta da 1.0.0.0: {port}. Removidas: {report.Removed.Count}. Preservadas: {report.Preserved.Count}.");
            return report;
        }

        private static bool IsAny(string value) => string.IsNullOrEmpty(value) || value == "*";
    }
}
