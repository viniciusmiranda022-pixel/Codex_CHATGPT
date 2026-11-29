using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DirectoryAnalyzer.Agent.Modules;
using DirectoryAnalyzer.Contracts;
using DirectoryAnalyzer.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DirectoryAnalyzer.Agent.Tests
{
    /// <summary>
    /// Revisão da #49 (comentário 7230973024): linhas descartadas após a execução não podem virar
    /// "Recusado" na WPF, e o domínio já resolvido pelo RootDSE acompanha uma falha posterior.
    /// Dados sintéticos: floresta origem.example, domínio filho filho.origem.example.
    /// </summary>
    [TestClass]
    public class ScopeOutcomeTests
    {
        internal const string ChildNc = "DC=filho,DC=origem,DC=example";
        internal const string ParentNc = "DC=origem,DC=example";
        internal static readonly AgentIdentity ConfiguredIdentity = new AgentIdentity("agente-filho-01", "SRV-FILHO-01", "configurado.example");

        [TestMethod]
        public async Task FailureAfterRootDse_PreservesResolvedDomainAndCause()
        {
            var executor = new ScopedQueryExecutor(
                () => DirectoryQueryScopeTests.ChildDomainRootDse(),
                (scope, _) => throw new InvalidOperationException("Servidor LDAP ficticio indisponivel"));
            var processor = new AgentJobProcessor(ModuleCatalog.CreateDefault(), executor, ConfiguredIdentity);

            var result = await processor.ProcessAsync("job-1", SyntheticData.UsersRequest(ConfiguredIdentity.AgentId), null, CancellationToken.None);

            Assert.AreEqual("filho.origem.example", result.Domain, "Domínio resolvido pelo RootDSE, não o configurado.");
            Assert.AreEqual(0, result.Items.Count);
            Assert.AreEqual(1, result.Errors.Count);
            Assert.AreEqual("ExecutionFailed", result.Errors[0].Code);
            Assert.AreEqual("AgentExecution", result.Errors[0].ExceptionType);
            StringAssert.Contains(result.Errors[0].Details, "Servidor LDAP ficticio indisponivel");
            StringAssert.Contains(result.Summary, "Domínio: filho.origem.example");
        }

        [TestMethod]
        public async Task CollectorFailureCode_IsPreservedWithResolvedDomain()
        {
            var executor = new ScopedQueryExecutor(
                () => DirectoryQueryScopeTests.ChildDomainRootDse(),
                (scope, _) => Task.FromResult(ModuleExecutionOutcome.Failure("LdapError", "Falha de leitura sintética.")));
            var processor = new AgentJobProcessor(ModuleCatalog.CreateDefault(), executor, ConfiguredIdentity);

            var result = await processor.ProcessAsync("job-2", SyntheticData.UsersRequest(ConfiguredIdentity.AgentId), null, CancellationToken.None);

            Assert.AreEqual("filho.origem.example", result.Domain);
            Assert.AreEqual("LdapError", result.Errors.Single().Code);
            Assert.AreEqual("Falha de leitura sintética.", result.Errors.Single().Message);
        }

        [TestMethod]
        public async Task RootDseFailure_LeavesEffectiveDomainIndeterminate_AndRunsNoQuery()
        {
            var queries = 0;
            var executor = new ScopedQueryExecutor(
                () => throw new InvalidOperationException("RootDSE sintético inacessível"),
                (scope, _) => { queries++; return Task.FromResult(ModuleExecutionOutcome.Success(Array.Empty<IReadOnlyDictionary<string, string>>(), scope)); });
            var processor = new AgentJobProcessor(ModuleCatalog.CreateDefault(), executor, ConfiguredIdentity);

            var result = await processor.ProcessAsync("job-3", SyntheticData.UsersRequest(ConfiguredIdentity.AgentId), null, CancellationToken.None);

            Assert.AreEqual(0, queries);
            Assert.IsNull(result.Domain, "Sem RootDSE o domínio efetivo é indeterminado, não o texto da configuração.");
            Assert.AreEqual("ScopeUnavailable", result.Errors.Single().Code);
            StringAssert.Contains(result.Summary, "Domínio: " + AgentJobProcessor.IndeterminateDomain);
        }

        [TestMethod]
        public void Classification_DistinguishesRejectedPartialScopeFailureAndEmpty()
        {
            var partial = CollectionOutcome.FromModuleResult(Result(items: 1, error: (AgentJobProcessor.OutOfScopeCode, AgentJobProcessor.ScopeFilterExceptionType)));
            var scopeFailure = CollectionOutcome.FromModuleResult(Result(items: 0, error: (AgentJobProcessor.OutOfScopeCode, AgentJobProcessor.ScopeFilterExceptionType)));
            var rejected = CollectionOutcome.FromModuleResult(Result(items: 0, error: ("UnknownParameter", AgentJobProcessor.GateExceptionType)));
            var empty = CollectionOutcome.FromModuleResult(Result(items: 0, error: null));

            Assert.AreEqual(CollectionOutcomeKind.Partial, partial.Kind);
            Assert.AreEqual("Parcial", partial.DashboardStatus);
            Assert.AreEqual(CollectionOutcomeKind.OutOfScope, scopeFailure.Kind);
            Assert.AreEqual("Falha de escopo", scopeFailure.DashboardStatus);
            Assert.AreEqual(CollectionOutcomeKind.Rejected, rejected.Kind);
            Assert.AreEqual(CollectionOutcomeKind.CompletedEmpty, empty.Kind);
            Assert.AreEqual(4, new[] { partial, scopeFailure, rejected, empty }.Select(o => o.DashboardStatus).Distinct().Count());

            Assert.IsTrue(partial.ReplacesDisplayedItems);
            Assert.IsTrue(scopeFailure.ReplacesDisplayedItems, "Falha de escopo limpa a grade em vez de manter a coleta anterior.");
            Assert.IsFalse(rejected.ReplacesDisplayedItems, "Recusa antes da execução não toca a grade.");
            Assert.AreEqual(0, rejected.DisplayItems.Count);

            // Resultado de agente anterior a esta revisão (descarte marcado como AgentGate): com itens, é parcial, nunca recusa.
            var legacyMarker = CollectionOutcome.FromModuleResult(Result(items: 1, error: (AgentJobProcessor.OutOfScopeCode, AgentJobProcessor.GateExceptionType)));
            Assert.AreEqual(CollectionOutcomeKind.Partial, legacyMarker.Kind);
            Assert.AreEqual(1, legacyMarker.DisplayItems.Count);
        }

        [TestMethod]
        public void AgentAndWpf_ShareTheScopeFilterMarker()
        {
            Assert.AreEqual(AgentJobProcessor.ScopeFilterExceptionType, CollectionOutcome.ScopeFilterExceptionType);
            Assert.AreEqual(AgentJobProcessor.OutOfScopeCode, CollectionOutcome.OutOfScopeCode);
            Assert.AreEqual(AgentJobProcessor.GateExceptionType, CollectionOutcome.GateExceptionType);
            Assert.AreNotEqual(AgentJobProcessor.GateExceptionType, AgentJobProcessor.ScopeFilterExceptionType);
        }

        private static ModuleResult Result(int items, (string Code, string Type)? error)
        {
            var result = new ModuleResult { ModuleName = "GetUsers", AgentId = "agente-filho-01", Domain = "filho.origem.example" };
            for (var i = 0; i < items; i++)
            {
                result.Items.Add(new ResultItem { Columns = { ["SamAccountName"] = $"usuario.ficticio{i:00}" } });
            }

            if (error != null)
            {
                result.Errors.Add(new ErrorInfo { Code = error.Value.Code, Message = "sintético", ExceptionType = error.Value.Type });
            }

            return result;
        }

        /// <summary>Executor que usa o mesmo ScopedModuleExecution do BrokerAgentWorker, com RootDSE e consulta sintéticos.</summary>
        internal sealed class ScopedQueryExecutor : IModuleExecutor
        {
            private readonly Func<RootDseSnapshot> _rootDse;
            private readonly Func<DirectoryQueryScope, CancellationToken, Task<ModuleExecutionOutcome>> _query;

            public ScopedQueryExecutor(Func<RootDseSnapshot> rootDse, Func<DirectoryQueryScope, CancellationToken, Task<ModuleExecutionOutcome>> query)
            {
                _rootDse = rootDse;
                _query = query;
            }

            public Task<ModuleExecutionOutcome> ExecuteAsync(ModuleDefinition module, IReadOnlyDictionary<string, string> parameters, CancellationToken token)
                => ScopedModuleExecution.RunAsync(_rootDse, _query, token);

            public static ScopedQueryExecutor ReturningDns(params string[] dns) => new ScopedQueryExecutor(
                () => DirectoryQueryScopeTests.ChildDomainRootDse(),
                (scope, _) => Task.FromResult(ModuleExecutionOutcome.Success(dns
                    .Select((dn, index) => (IReadOnlyDictionary<string, string>)new Dictionary<string, string>
                    {
                        ["SamAccountName"] = dn.Split(',')[0].Substring(3),
                        ["DisplayName"] = "Usuário Fictício " + index,
                        ["Enabled"] = "true",
                        ["DistinguishedName"] = dn
                    })
                    .ToList(), scope)));
        }
    }
}
