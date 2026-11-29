using System;
using System.Collections.Generic;

namespace DirectoryAnalyzer.Agent.Setup
{
    /// <summary>
    /// Leitura da API de firewall do Windows (HNetCfg.FwPolicy2). Usado somente pelo modo
    /// --review-legacy-firewall-rule, executado pelo MSI como SYSTEM numa atualização. Somente leitura:
    /// não renomeia, altera nem remove regras. O serviço (NetworkService) nunca chama este código.
    /// </summary>
    internal sealed class WindowsFirewallRuleReader : IFirewallRuleReader
    {
        private readonly dynamic _policy;

        public WindowsFirewallRuleReader()
        {
            var type = Type.GetTypeFromProgID("HNetCfg.FwPolicy2", throwOnError: true);
            _policy = Activator.CreateInstance(type);
        }

        public IReadOnlyList<FirewallRuleInfo> FindByName(string name)
        {
            var list = new List<FirewallRuleInfo>();
            foreach (dynamic rule in _policy.Rules)
            {
                if (!string.Equals((string)rule.Name, name, StringComparison.Ordinal))
                {
                    continue;
                }

                list.Add(new FirewallRuleInfo
                {
                    Name = rule.Name,
                    Direction = (int)rule.Direction,
                    Action = (int)rule.Action,
                    Protocol = (int)rule.Protocol,
                    LocalPorts = rule.LocalPorts,
                    RemotePorts = rule.RemotePorts,
                    LocalAddresses = rule.LocalAddresses,
                    RemoteAddresses = rule.RemoteAddresses,
                    ApplicationName = rule.ApplicationName,
                    ServiceName = rule.serviceName,
                    Grouping = rule.Grouping,
                    Description = rule.Description,
                    Profiles = (int)rule.Profiles
                });
            }

            return list;
        }
    }
}
