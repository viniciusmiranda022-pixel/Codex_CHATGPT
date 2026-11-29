using System;
using System.Collections.Generic;

namespace DirectoryAnalyzer.Agent.Setup
{
    /// <summary>
    /// Acesso à API de firewall do Windows (HNetCfg.FwPolicy2). Usado somente pelo modo
    /// --remove-legacy-firewall-rule, executado pelo MSI como SYSTEM numa atualização. O serviço
    /// (NetworkService) nunca chama este código.
    /// </summary>
    internal sealed class WindowsFirewallRuleStore : IFirewallRuleStore
    {
        private readonly dynamic _policy;

        public WindowsFirewallRuleStore()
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
                    Profiles = (int)rule.Profiles,
                    Handle = rule
                });
            }

            return list;
        }

        public void Remove(FirewallRuleInfo rule)
        {
            // INetFwRules.Remove(name) apaga por nome; renomear antes garante que só esta regra saia.
            dynamic native = rule.Handle;
            var unique = LegacyFirewallCleanup.LegacyRuleName + " (1.0.0.0 legado " + Guid.NewGuid().ToString("N") + ")";
            native.Name = unique;
            _policy.Rules.Remove(unique);
        }
    }
}
