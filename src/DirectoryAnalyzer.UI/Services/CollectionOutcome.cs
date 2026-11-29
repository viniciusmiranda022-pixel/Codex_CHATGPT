using System;
using System.Linq;
using DirectoryAnalyzer.Contracts;

namespace DirectoryAnalyzer.Services
{
    /// <summary>
    /// Desfecho de uma coleta, como a WPF deve exibi-lo. Separa "coleta válida sem itens" de
    /// "pedido recusado" e de "agente indisponível", que antes chegavam todos como 0 itens.
    /// </summary>
    public enum CollectionOutcomeKind
    {
        Completed = 0,
        CompletedEmpty = 1,
        Partial = 2,
        Rejected = 3,
        AgentUnavailable = 4,
        Failed = 5,
        ModuleUnavailable = 6,
        Canceled = 7,

        /// <summary>O agente executou, mas descartou todas as linhas por estarem fora do escopo. Não é inventário vazio.</summary>
        OutOfScope = 8
    }

    public sealed class CollectionOutcome
    {
        public const string GateExceptionType = "AgentGate";
        public const string ScopeFilterExceptionType = "AgentScopeFilter";
        public const string OutOfScopeCode = "OutOfScopeDiscarded";

        private CollectionOutcome(CollectionOutcomeKind kind, ModuleResult result, string code, string message)
        {
            Kind = kind;
            Result = result;
            Code = code ?? string.Empty;
            Message = message ?? string.Empty;
        }

        public CollectionOutcomeKind Kind { get; }

        /// <summary>ModuleResult devolvido pelo agente; null quando o pedido não chegou ao agente.</summary>
        public ModuleResult Result { get; }

        public string Code { get; }
        public string Message { get; }

        public int ItemCount => Result?.Items?.Count ?? 0;
        public int ErrorCount => Result?.Errors?.Count ?? (IsSuccess ? 0 : 1);

        /// <summary>True apenas quando o agente executou o módulo (com ou sem itens).</summary>
        public bool IsSuccess => Kind == CollectionOutcomeKind.Completed
            || Kind == CollectionOutcomeKind.CompletedEmpty
            || Kind == CollectionOutcomeKind.Partial;

        /// <summary>
        /// A grade deve ser substituída pelos itens deste resultado. Vale quando o agente executou a coleta
        /// (inclusive falha de escopo, que limpa a grade em vez de manter dados anteriores ao lado do erro).
        /// Recusa, indisponibilidade e falha não tocam a grade.
        /// </summary>
        public bool ReplacesDisplayedItems => IsSuccess || Kind == CollectionOutcomeKind.OutOfScope;

        /// <summary>Itens a exibir quando <see cref="ReplacesDisplayedItems"/>; nunca inclui linhas descartadas pelo agente.</summary>
        public System.Collections.Generic.IReadOnlyList<ResultItem> DisplayItems =>
            ReplacesDisplayedItems && Result?.Items != null
                ? (System.Collections.Generic.IReadOnlyList<ResultItem>)Result.Items
                : Array.Empty<ResultItem>();

        /// <summary>Texto registrado no painel (DashboardService).</summary>
        public string DashboardStatus
        {
            get
            {
                switch (Kind)
                {
                    case CollectionOutcomeKind.Completed: return "Concluído";
                    case CollectionOutcomeKind.CompletedEmpty: return "Concluído (0 itens)";
                    case CollectionOutcomeKind.Partial: return "Parcial";
                    case CollectionOutcomeKind.Rejected: return "Recusado";
                    case CollectionOutcomeKind.AgentUnavailable: return "Agente indisponível";
                    case CollectionOutcomeKind.ModuleUnavailable: return "Indisponível nesta versão";
                    case CollectionOutcomeKind.Canceled: return "Cancelado";
                    case CollectionOutcomeKind.OutOfScope: return "Falha de escopo";
                    default: return "Com erros";
                }
            }
        }

        /// <summary>Mensagem exibida na tela, com o código quando houver.</summary>
        public string DescribeForUser(string itemNoun)
        {
            var codeSuffix = string.IsNullOrEmpty(Code) ? string.Empty : $" [{Code}]";
            switch (Kind)
            {
                case CollectionOutcomeKind.Completed:
                    return $"✅ Coleta concluída. {ItemCount} {itemNoun}.";
                case CollectionOutcomeKind.CompletedEmpty:
                    return $"✅ Coleta concluída pelo agente {Result?.AgentId}: nenhum {itemNoun} encontrado.";
                case CollectionOutcomeKind.Partial:
                    return $"⚠️ Coleta parcial: {ItemCount} {itemNoun} exibidos{codeSuffix}: {Message}";
                case CollectionOutcomeKind.Rejected:
                    return $"⛔ Pedido recusado antes da execução{codeSuffix}: {Message}";
                case CollectionOutcomeKind.AgentUnavailable:
                    return $"🔌 Agente indisponível{codeSuffix}: {Message}";
                case CollectionOutcomeKind.ModuleUnavailable:
                    return $"🚧 Módulo temporariamente indisponível{codeSuffix}: {Message}";
                case CollectionOutcomeKind.Canceled:
                    return "⚠️ Coleta cancelada pelo usuário.";
                case CollectionOutcomeKind.OutOfScope:
                    return $"⛔ Falha de escopo{codeSuffix}: {Message} Nenhum {itemNoun} foi aceito; isto não é um inventário vazio.";
                default:
                    return $"❌ Falha na coleta{codeSuffix}: {Message}";
            }
        }

        public static CollectionOutcome Rejected(string code, string message) => new CollectionOutcome(CollectionOutcomeKind.Rejected, null, code, message);

        public static CollectionOutcome AgentUnavailable(string code, string message) => new CollectionOutcome(CollectionOutcomeKind.AgentUnavailable, null, code, message);

        public static CollectionOutcome Failed(string code, string message) => new CollectionOutcome(CollectionOutcomeKind.Failed, null, code, message);

        public static CollectionOutcome ModuleUnavailable(string code, string message) => new CollectionOutcome(CollectionOutcomeKind.ModuleUnavailable, null, code, message);

        public static CollectionOutcome Canceled() => new CollectionOutcome(CollectionOutcomeKind.Canceled, null, "Canceled", "Cancelado pelo usuário.");

        /// <summary>Classifica o ModuleResult devolvido pelo agente.</summary>
        public static CollectionOutcome FromModuleResult(ModuleResult result)
        {
            if (result == null)
            {
                return Failed("ResultMissing", "O Broker não devolveu o resultado do job.");
            }

            var errors = result.Errors?.Where(e => e != null).ToList() ?? new System.Collections.Generic.List<ErrorInfo>();
            var items = result.Items?.Count ?? 0;

            // AgentGate = recusa ANTES da execução. Só é recusa se nada foi coletado. O agente anterior à revisão
            // 463c308 também marcava o descarte pós-execução como AgentGate; o código OutOfScopeDiscarded
            // identifica esse descarte em qualquer formato e nunca conta como recusa.
            var gate = errors.FirstOrDefault(e => string.Equals(e.ExceptionType, GateExceptionType, StringComparison.Ordinal) && !IsScopeDiscard(e));
            if (gate != null && items == 0)
            {
                return new CollectionOutcome(CollectionOutcomeKind.Rejected, result, gate.Code, gate.Message);
            }

            // Linhas descartadas DEPOIS da execução: parcial se sobrou item válido; falha de escopo se nada sobrou.
            var scopeDiscard = errors.FirstOrDefault(IsScopeDiscard);
            if (scopeDiscard != null && items == 0)
            {
                return new CollectionOutcome(CollectionOutcomeKind.OutOfScope, result, scopeDiscard.Code, scopeDiscard.Message);
            }

            if (errors.Count > 0 && items == 0)
            {
                return new CollectionOutcome(CollectionOutcomeKind.Failed, result, errors[0].Code, errors[0].Message);
            }

            if (errors.Count > 0)
            {
                return new CollectionOutcome(CollectionOutcomeKind.Partial, result, errors[0].Code, errors[0].Message);
            }

            return items == 0
                ? new CollectionOutcome(CollectionOutcomeKind.CompletedEmpty, result, null, result.Summary)
                : new CollectionOutcome(CollectionOutcomeKind.Completed, result, null, result.Summary);
        }
        /// <summary>
        /// Descarte de linhas depois da execução, no formato atual (ExceptionType AgentScopeFilter) ou no
        /// formato do agente anterior (Code OutOfScopeDiscarded com ExceptionType AgentGate).
        /// </summary>
        private static bool IsScopeDiscard(ErrorInfo error) =>
            string.Equals(error.ExceptionType, ScopeFilterExceptionType, StringComparison.Ordinal)
            || string.Equals(error.Code, OutOfScopeCode, StringComparison.Ordinal);

        /// <summary>
        /// Aplica o desfecho a uma grade: substitui o conteúdo por <see cref="DisplayItems"/> quando
        /// <see cref="ReplacesDisplayedItems"/> e deixa a grade intacta nos demais casos. Retorna true se a grade mudou.
        /// </summary>
        public bool ApplyToGrid<T>(System.Collections.Generic.ICollection<T> grid, Func<ResultItem, T> map)
        {
            if (grid == null) throw new ArgumentNullException(nameof(grid));
            if (map == null) throw new ArgumentNullException(nameof(map));
            if (!ReplacesDisplayedItems)
            {
                return false;
            }

            grid.Clear();
            foreach (var item in DisplayItems)
            {
                grid.Add(map(item));
            }

            return true;
        }
    }

    /// <summary>Lançada pelas APIs que devolvem ModuleResult quando o agente não executou a coleta.</summary>
    public sealed class CollectionNotExecutedException : InvalidOperationException
    {
        public CollectionNotExecutedException(CollectionOutcome outcome)
            : base(outcome?.DescribeForUser("itens"))
        {
            Outcome = outcome;
        }

        public CollectionOutcome Outcome { get; }
    }
}
