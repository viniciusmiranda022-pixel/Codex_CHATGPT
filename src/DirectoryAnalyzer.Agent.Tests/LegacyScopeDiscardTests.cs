using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DirectoryAnalyzer.Agent.Modules;
using DirectoryAnalyzer.Contracts;
using DirectoryAnalyzer.Services;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DirectoryAnalyzer.Agent.Tests
{
    /// <summary>
    /// Revisão da #48 (comentário 7264523822): o agente anterior a 463c308 marcava o descarte pós-execução
    /// com ExceptionType = AgentGate junto do código OutOfScopeDiscarded. Sem itens, a WPF não pode tratar
    /// esse resultado como recusa: deve limpar a grade e mostrar "Falha de escopo". Uma recusa real antes da
    /// execução continua "Recusado" e mantém a grade. Dados sintéticos: domínio filho.origem.example.
    /// </summary>
    [TestClass]
    public class LegacyScopeDiscardTests
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

        [TestMethod]
        public void LegacyTotalDiscard_IsScopeFailure_AndClearsTheGrid()
        {
            var legacy = new ModuleResult { ModuleName = "GetUsers", AgentId = "agente-filho-01", Domain = "filho.origem.example" };
            legacy.Errors.Add(new ErrorInfo
            {
                Code = AgentJobProcessor.OutOfScopeCode,
                Message = "1 objeto(s) fora de " + ScopeOutcomeTests.ChildNc + " foram descartados pelo agente.",
                ExceptionType = AgentJobProcessor.GateExceptionType
            });

            var outcome = CollectionOutcome.FromModuleResult(legacy);
            var grid = new ObservableCollection<string> { "usuario.anterior" };
            var changed = outcome.ApplyToGrid(grid, i => i.Columns["SamAccountName"]);

            Assert.AreEqual(CollectionOutcomeKind.OutOfScope, outcome.Kind, outcome.Message);
            Assert.AreEqual("Falha de escopo", outcome.DashboardStatus);
            Assert.AreEqual(AgentJobProcessor.OutOfScopeCode, outcome.Code);
            Assert.IsTrue(changed);
            Assert.AreEqual(0, grid.Count, "Descarte total limpa a grade em vez de manter a coleta anterior.");
        }

        [TestMethod]
        public void LegacyRealRejection_StaysRejected_AndKeepsTheGrid()
        {
            var rejected = new ModuleResult { AgentId = "agente-filho-01", Summary = AgentJobProcessor.RejectedSummary };
            rejected.Errors.Add(new ErrorInfo
            {
                Code = GateErrorCodes.UnknownParameter,
                Message = "Parâmetro 'LdapFilter' não é aceito.",
                ExceptionType = AgentJobProcessor.GateExceptionType
            });

            var outcome = CollectionOutcome.FromModuleResult(rejected);
            var grid = new ObservableCollection<string> { "usuario.anterior" };
            var changed = outcome.ApplyToGrid(grid, i => i.Columns["SamAccountName"]);

            Assert.AreEqual(CollectionOutcomeKind.Rejected, outcome.Kind);
            Assert.AreEqual("Recusado", outcome.DashboardStatus);
            Assert.IsFalse(changed);
            CollectionAssert.AreEqual(new[] { "usuario.anterior" }, grid.ToArray());
        }

        [TestMethod]
        public void GateRejection_TakesPrecedence_OverADiscardMarkerInTheSameResult()
        {
            // Não ocorre com o agente atual (o gate recusa antes de executar), mas a classificação não pode
            // transformar uma recusa real em falha de escopo só porque o marcador de descarte também apareceu.
            var mixed = new ModuleResult();
            mixed.Errors.Add(new ErrorInfo { Code = AgentJobProcessor.OutOfScopeCode, ExceptionType = AgentJobProcessor.GateExceptionType });
            mixed.Errors.Add(new ErrorInfo { Code = GateErrorCodes.TargetMismatch, ExceptionType = AgentJobProcessor.GateExceptionType });

            Assert.AreEqual(CollectionOutcomeKind.Rejected, CollectionOutcome.FromModuleResult(mixed).Kind);
            Assert.AreEqual(GateErrorCodes.TargetMismatch, CollectionOutcome.FromModuleResult(mixed).Code);
        }

        [TestMethod]
        public async Task LegacyAgentThroughBroker_TotalDiscardClearsGrid_RealRejectionKeepsIt()
        {
            await using var factory = new WebApplicationFactory<Program>();
            var rows = new Queue<string[]>(new[]
            {
                new[] { "CN=usuario.ficticio01,CN=Users," + ScopeOutcomeTests.ChildNc },
                new[] { "CN=usuario.pai,CN=Users," + ScopeOutcomeTests.ParentNc }
            });
            var executor = new ScopeOutcomeTests.ScopedQueryExecutor(
                () => DirectoryQueryScopeTests.ChildDomainRootDse(),
                (scope, _) => Task.FromResult(ModuleExecutionOutcome.Success(rows.Dequeue()
                    .Select(dn => (IReadOnlyDictionary<string, string>)new Dictionary<string, string>
                    {
                        ["SamAccountName"] = dn.Split(',')[0].Substring(3),
                        ["Enabled"] = "true",
                        [AgentJobProcessor.DistinguishedNameColumn] = dn
                    })
                    .ToList(), scope)));
            var calls = 0;
            var counted = new CountingExecutor(executor, () => Interlocked.Increment(ref calls));
            await using var connection = await ConnectLegacyAgentAsync(factory, ScopeOutcomeTests.ConfiguredIdentity, counted);

            var ui = new BrokerJobService(new BrokerClientSettings
            {
                BrokerBaseUrl = factory.Server.BaseAddress.ToString(),
                PollIntervalSeconds = 1,
                RequestTimeoutSeconds = 30,
                TargetAgentId = ScopeOutcomeTests.ConfiguredIdentity.AgentId
            }, () => factory.Server.CreateHandler());
            var grid = new ObservableCollection<string>();
            var dashboard = new List<string>();
            using var cts = new CancellationTokenSource(Timeout);

            async Task<CollectionOutcome> RunAsync(Dictionary<string, string> parameters)
            {
                var outcome = await ui.ExecuteModuleAsync("GetUsers", parameters, "operador.ficticio", cts.Token);
                outcome.ApplyToGrid(grid, i => i.Columns["SamAccountName"]);
                dashboard.Add(outcome.DashboardStatus);
                return outcome;
            }

            // 1. Coleta válida popula a grade.
            var valid = await RunAsync(new Dictionary<string, string> { ["IncludeDisabled"] = "false" });
            Assert.AreEqual(CollectionOutcomeKind.Completed, valid.Kind, valid.Message);
            CollectionAssert.AreEqual(new[] { "usuario.ficticio01" }, grid.ToArray());

            // 2. Recusa real antes da execução (formato idêntico no agente antigo e no atual): mantém a grade.
            var rejected = await RunAsync(new Dictionary<string, string> { ["LdapFilter"] = "(objectClass=*)" });
            Assert.AreEqual(CollectionOutcomeKind.Rejected, rejected.Kind, rejected.Message);
            Assert.AreEqual(GateErrorCodes.UnknownParameter, rejected.Code);
            StringAssert.Contains(rejected.DescribeForUser("usuários"), "Pedido recusado antes da execução");
            CollectionAssert.AreEqual(new[] { "usuario.ficticio01" }, grid.ToArray(), "Recusa não apaga a coleta anterior.");
            Assert.AreEqual(1, calls, "A recusa ocorre antes do executor.");

            // 3. Agente antigo descarta todas as linhas (AgentGate + OutOfScopeDiscarded): falha de escopo, grade limpa.
            var scopeFailure = await RunAsync(new Dictionary<string, string> { ["IncludeDisabled"] = "false" });
            Assert.AreEqual(CollectionOutcomeKind.OutOfScope, scopeFailure.Kind, scopeFailure.Message);
            Assert.AreEqual(AgentJobProcessor.GateExceptionType, scopeFailure.Result.Errors.Single().ExceptionType, "O resultado deve estar no formato antigo.");
            Assert.AreEqual(AgentJobProcessor.OutOfScopeCode, scopeFailure.Code);
            StringAssert.Contains(scopeFailure.DescribeForUser("usuários"), "não é um inventário vazio");
            Assert.AreEqual(0, grid.Count, "Descarte total limpa a grade.");
            Assert.AreEqual(2, calls);

            CollectionAssert.AreEqual(new[] { "Concluído", "Recusado", "Falha de escopo" }, dashboard);
        }

        /// <summary>
        /// Agente com o formato de resultado anterior a 463c308: mesmo gate e mesmo executor, mas o descarte
        /// pós-execução sai com ExceptionType = AgentGate, como em adf09e1.
        /// </summary>
        private static async Task<HubConnection> ConnectLegacyAgentAsync(WebApplicationFactory<Program> factory, AgentIdentity identity, IModuleExecutor executor)
        {
            var connection = new HubConnectionBuilder()
                .WithUrl(new Uri(factory.Server.BaseAddress, "agent-hub"), options =>
                {
                    options.Transports = HttpTransportType.LongPolling;
                    options.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
                })
                .Build();

            var processor = new AgentJobProcessor(ModuleCatalog.CreateDefault(), executor, identity);
            connection.On<string, JobRequest>("DispatchJob", async (jobId, request) =>
            {
                var result = await processor.ProcessAsync(jobId, request, null, CancellationToken.None);
                foreach (var error in result.Errors.Where(e => e.ExceptionType == AgentJobProcessor.ScopeFilterExceptionType))
                {
                    error.ExceptionType = AgentJobProcessor.GateExceptionType;
                }

                await connection.InvokeAsync("SubmitResult", jobId, result);
            });

            await connection.StartAsync();
            await connection.InvokeAsync("AgentConnect", new AgentDescriptor
            {
                AgentId = identity.AgentId,
                Host = identity.Host,
                Capabilities = new List<string>(ModuleCatalog.CreateDefault().ModuleNames)
            });

            return connection;
        }

        private sealed class CountingExecutor : IModuleExecutor
        {
            private readonly IModuleExecutor _inner;
            private readonly Action _onCall;

            public CountingExecutor(IModuleExecutor inner, Action onCall)
            {
                _inner = inner;
                _onCall = onCall;
            }

            public Task<ModuleExecutionOutcome> ExecuteAsync(ModuleDefinition module, IReadOnlyDictionary<string, string> parameters, CancellationToken token)
            {
                _onCall();
                return _inner.ExecuteAsync(module, parameters, token);
            }
        }
    }
}
