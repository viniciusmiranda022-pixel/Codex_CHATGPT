using System;
using System.Collections.Generic;
using System.Globalization;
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

        public override string ToString()
            => $"'{Name}' dir={Direction} action={Action} protocol={Protocol} localport={LocalPorts} program={ApplicationName ?? "-"} service={ServiceName ?? "-"} group={Grouping ?? "-"}";
    }

    /// <summary>
    /// Leitura das regras de firewall. Não há operação de remoção: a revisão da 1.0.0.0 só inventaria e
    /// registra (issue #48, comentário 7264523822).
    /// </summary>
    public interface IFirewallRuleReader
    {
        IReadOnlyList<FirewallRuleInfo> FindByName(string name);
    }

    public sealed class LegacyReviewReport
    {
        /// <summary>Regras com exatamente a forma criada pela 1.0.0.0 nesta porta. Preservadas: a autoria não é comprovável.</summary>
        public List<string> MatchingLegacyShape { get; } = new List<string>();

        /// <summary>Regras homônimas com outra forma. Preservadas.</summary>
        public List<string> OtherHomonyms { get; } = new List<string>();

        public List<string> Messages { get; } = new List<string>();

        /// <summary>Há ao menos uma regra homônima: o administrador decide se a remove.</summary>
        public bool PendingReview => MatchingLegacyShape.Count > 0 || OtherHomonyms.Count > 0;

        public int ExitCode => PendingReview ? 3 : 0;
    }

    /// <summary>
    /// Revisão, numa atualização da 1.0.0.0, da regra de entrada que aquela versão PODERIA ter criado com
    /// <c>netsh advfirewall firewall add rule name="DirectoryAnalyzer Agent" dir=in action=allow protocol=TCP localport=[LISTENPORT]</c>.
    /// Nenhuma regra é removida. A 1.0.0.0 gravava o BindPrefix mesmo com CREATEFIREWALLRULE=0 (padrão) e
    /// não registrava se criou a regra; uma regra idêntica criada pela equipe de rede na mesma porta é
    /// indistinguível. Sem evidência independente de propriedade, a remoção fica com o administrador: o
    /// agente lista cada homônima, indica as que têm a forma da 1.0.0.0 e devolve o código de pendência.
    /// </summary>
    public static class LegacyFirewallReview
    {
        public const string LegacyRuleName = "DirectoryAnalyzer Agent";
        public const string OwnershipUnproven = "forma idêntica à da 1.0.0.0, mas a autoria não é comprovável (a 1.0.0.0 não registrava CREATEFIREWALLRULE); remoção a cargo do administrador";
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
        public static string WhyNotLegacyShape(FirewallRuleInfo rule, int legacyPort)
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

        public static LegacyReviewReport Run(string legacyBindPrefix, IFirewallRuleReader reader)
        {
            if (reader == null) throw new ArgumentNullException(nameof(reader));
            var report = new LegacyReviewReport();
            var homonyms = reader.FindByName(LegacyRuleName);
            var portKnown = TryParseLegacyPort(legacyBindPrefix, out var port);

            foreach (var rule in homonyms)
            {
                if (!portKnown)
                {
                    report.OtherHomonyms.Add($"{rule} — porta da 1.0.0.0 indeterminada");
                    continue;
                }

                var reason = WhyNotLegacyShape(rule, port);
                if (reason == null)
                {
                    report.MatchingLegacyShape.Add($"{rule} — {OwnershipUnproven}");
                }
                else
                {
                    report.OtherHomonyms.Add($"{rule} — {reason}");
                }
            }

            report.Messages.Add(portKnown
                ? $"Porta da 1.0.0.0: {port}."
                : "BindPrefix da 1.0.0.0 ausente ou fora do formato https://+:PORTA/agent/.");
            report.Messages.Add($"Nenhuma regra removida. Com a forma da 1.0.0.0: {report.MatchingLegacyShape.Count}. Outras homônimas: {report.OtherHomonyms.Count}.");
            if (report.PendingReview)
            {
                report.Messages.Add($"PENDENTE: o administrador confere a origem de cada regra '{LegacyRuleName}' e a remove manualmente, se for do produto.");
            }

            return report;
        }

        private static bool IsAny(string value) => string.IsNullOrEmpty(value) || value == "*";
    }
}
