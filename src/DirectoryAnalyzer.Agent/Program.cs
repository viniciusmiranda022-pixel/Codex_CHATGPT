using System;
using System.IO;
using System.ServiceProcess;
using DirectoryAnalyzer.Agent.Broker;
using DirectoryAnalyzer.Agent.Contracts.Services;
using DirectoryAnalyzer.Agent.Setup;

namespace DirectoryAnalyzer.Agent
{
    internal static class Program
    {
        /// <summary>Código de saída quando a configuração é recusada localmente (nenhuma conexão foi tentada).</summary>
        internal const int InvalidConfigurationExitCode = 78;

        internal const string ReviewLegacyFirewallFlag = "--review-legacy-firewall-rule";
        internal const string LegacyBindPrefixFlag = "--legacy-bind-prefix";

        private static int Main(string[] args)
        {
            if (args != null && args.Length > 0 && string.Equals(args[0], ReviewLegacyFirewallFlag, StringComparison.Ordinal))
            {
                return RunLegacyFirewallReview(args);
            }

            if (HasDoctorFlag(args))
            {
                return RunDoctor();
            }

            var policy = new PathPolicy();
            var resolver = new ConfigurationResolver(policy);
            // Só a pasta protegida pelo MSI e o registro: o caminho legado (gravável por usuários) é ignorado,
            // e a configuração montada do registro não é gravada em disco (a conta do serviço só lê a pasta).
            var resolution = resolver.ResolveAgentConfig(allowLegacyMigration: false);
            var loadResult = AgentConfigLoader.Load(resolution.SelectedPath, persistWhenMissing: false);
            var config = loadResult.Config;
            System.Net.ServicePointManager.SecurityProtocol = System.Net.SecurityProtocolType.Tls12;

            var logger = new AgentLogger(config.LogPath);
            LogResolution(logger, resolution, loadResult);

            if (!BrokerEndpointPolicy.TryValidate(config.BrokerUrl, out _, out var endpointError))
            {
                var message = $"Configuração recusada antes de qualquer conexão: {endpointError} Corrija HKLM\\SOFTWARE\\DirectoryAnalyzer\\Agent\\BrokerUrl.";
                TryWriteLog(logger, AgentLogger.Create("config", "BrokerUrl", string.Empty, string.Empty, 0, "Error", null, message));
                Console.Error.WriteLine(message);
                return InvalidConfigurationExitCode;
            }

            if (Environment.UserInteractive)
            {
                var cts = new System.Threading.CancellationTokenSource();
                var worker = new BrokerAgentWorker(config);
                Console.WriteLine("Starting DirectoryAnalyzer agent in console mode...");
                Console.WriteLine("Press ENTER to stop.");
                _ = System.Threading.Tasks.Task.Run(() => worker.StartAsync(cts.Token));
                Console.ReadLine();
                cts.Cancel();
                worker.StopAsync().GetAwaiter().GetResult();
            }
            else
            {
                ServiceBase.Run(new InventoryAgentService(config));
            }

            return 0;
        }

        /// <summary>
        /// Executado pelo MSI (SYSTEM) somente numa atualização a partir da 1.0.0.0. Aceita exatamente
        /// "--review-legacy-firewall-rule --legacy-bind-prefix VALOR". Somente leitura: lista as regras
        /// homônimas da 1.0.0.0 no log e devolve 3 quando há pendência; nunca remove regras.
        /// </summary>
        private static int RunLegacyFirewallReview(string[] args)
        {
            var policy = new PathPolicy();
            var reportPath = Path.Combine(Path.GetDirectoryName(policy.DefaultAgentLogPath) ?? policy.ProgramDataRoot, "legacy-firewall-review.log");
            var lines = new System.Collections.Generic.List<string> { $"{DateTime.UtcNow:O} Revisão da regra de entrada da 1.0.0.0 (somente leitura)" };
            var exitCode = 0;
            try
            {
                var bindPrefix = args.Length == 3 && string.Equals(args[1], LegacyBindPrefixFlag, StringComparison.Ordinal) ? args[2] : null;
                if (args.Length != 3 || bindPrefix == null)
                {
                    lines.Add("Argumentos inesperados; nada foi verificado.");
                    exitCode = 2;
                }
                else
                {
                    var report = LegacyFirewallReview.Run(bindPrefix, new WindowsFirewallRuleReader());
                    lines.AddRange(report.Messages);
                    lines.AddRange(report.MatchingLegacyShape.ConvertAll(r => "PRESERVADA (revisar): " + r));
                    lines.AddRange(report.OtherHomonyms.ConvertAll(r => "PRESERVADA (revisar): " + r));
                    exitCode = report.ExitCode;
                }
            }
            catch (Exception ex)
            {
                lines.Add($"Falha: {ex.GetType().Name}: {ex.Message}. Nenhuma regra foi alterada.");
                exitCode = 1;
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(reportPath));
                File.AppendAllLines(reportPath, lines);
            }
            catch
            {
            }

            foreach (var line in lines)
            {
                Console.WriteLine(line);
            }

            return exitCode;
        }

        private static int RunDoctor()
        {
            var policy = new PathPolicy();
            var resolver = new ConfigurationResolver(policy);
            var resolution = resolver.ResolveAgentConfig(allowLegacyMigration: false);
            var defaultLogPath = policy.DefaultAgentLogPath;
            var logger = new AgentLogger(defaultLogPath);
            var failures = 0;

            WriteDiagnostic(logger, $"Modo doctor iniciado. Config path resolvido: {resolution.SelectedPath}");
            WriteDiagnostic(logger, $"Log path padrão: {defaultLogPath}");
            WriteDiagnostic(logger, $"Precedência: {string.Join(", ", resolution.PrecedenceOrder)}. Fonte: {resolution.Source}.");
            LogMigration(logger, resolution);

            if (!AgentConfigLoader.TryLoad(resolution.SelectedPath, false, out var loadResult, out var error))
            {
                failures++;
                WriteDiagnostic(logger, $"Falha ao ler JSON de config em {resolution.SelectedPath}. Erro: {error}");
                return 1;
            }

            var config = loadResult.Config;
            if (!string.IsNullOrWhiteSpace(config.LogPath) && !string.Equals(config.LogPath, defaultLogPath, StringComparison.OrdinalIgnoreCase))
            {
                logger = new AgentLogger(config.LogPath);
                WriteDiagnostic(logger, $"Log path efetivo detectado: {config.LogPath}");
            }

            if (!ValidateLogPath(config.LogPath, logger))
            {
                failures++;
            }

            var validationErrors = AgentConfigValidator.Validate(config);
            if (validationErrors.Count > 0)
            {
                failures++;
                WriteDiagnostic(logger, $"Campos obrigatórios ausentes ou inválidos: {string.Join("; ", validationErrors)}");
            }

            if (!BrokerEndpointPolicy.TryValidate(config.BrokerUrl, out _, out var endpointError))
            {
                failures++;
                WriteDiagnostic(logger, $"BrokerUrl recusado: {endpointError}");
            }

            WriteDiagnostic(logger, $"Log path efetivo: {config.LogPath}. Origem: {loadResult.LogPathSource}.");
            if (loadResult.RegistryOverrides.Count > 0)
            {
                WriteDiagnostic(logger, $"Overrides de registry aplicados: {string.Join(", ", loadResult.RegistryOverrides)}");
            }
            else
            {
                WriteDiagnostic(logger, "Sem overrides de registry aplicados.");
            }

            WriteDiagnostic(logger, failures == 0 ? "Doctor concluído com sucesso." : "Doctor concluiu com falhas.");
            return failures == 0 ? 0 : 1;
        }

        private static bool HasDoctorFlag(string[] args)
        {
            if (args == null)
            {
                return false;
            }

            foreach (var arg in args)
            {
                if (string.Equals(arg, "--doctor", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static void LogResolution(AgentLogger logger, ConfigurationResolutionResult resolution, AgentConfigLoadResult loadResult)
        {
            if (logger == null)
            {
                return;
            }

            TryWriteLog(logger, AgentLogger.Create("config", "Resolution", string.Empty, string.Empty, 0, "Info", null,
                $"Config path: {resolution.SelectedPath}. Fonte: {resolution.Source}."));
            if (!string.IsNullOrWhiteSpace(resolution.MigrationDetails))
            {
                TryWriteLog(logger, AgentLogger.Create("config", "Migration", string.Empty, string.Empty, 0, "Info", null,
                    resolution.MigrationDetails));
            }

            if (loadResult != null && loadResult.RegistryOverrides.Count > 0)
            {
                TryWriteLog(logger, AgentLogger.Create("config", "RegistryOverrides", string.Empty, string.Empty, 0, "Info", null,
                    $"Overrides: {string.Join(", ", loadResult.RegistryOverrides)}"));
            }
        }

        private static void LogMigration(AgentLogger logger, ConfigurationResolutionResult resolution)
        {
            if (!string.IsNullOrWhiteSpace(resolution.MigrationDetails))
            {
                WriteDiagnostic(logger, resolution.MigrationDetails);
            }
        }

        private static void WriteDiagnostic(AgentLogger logger, string message)
        {
            Console.WriteLine(message);
            if (logger == null)
            {
                return;
            }

            TryWriteLog(logger, AgentLogger.Create("doctor", "Diagnostic", string.Empty, string.Empty, 0, "Info", null, message));
        }

        private static void TryWriteLog(AgentLogger logger, AgentLogEntry entry)
        {
            try
            {
                logger.Write(entry);
            }
            catch
            {
            }
        }

        private static bool ValidateLogPath(string logPath, AgentLogger logger)
        {
            try
            {
                var directory = System.IO.Path.GetDirectoryName(logPath);
                if (!string.IsNullOrWhiteSpace(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                var testFile = System.IO.Path.Combine(directory ?? AppDomain.CurrentDomain.BaseDirectory, $"doctor_{Guid.NewGuid():N}.tmp");
                File.WriteAllText(testFile, "ok");
                File.Delete(testFile);
                WriteDiagnostic(logger, "Validação de escrita no diretório de log concluída.");
                return true;
            }
            catch (Exception ex)
            {
                WriteDiagnostic(logger, $"Falha ao validar escrita no diretório de log. Erro: {ex.Message}");
                return false;
            }
        }
    }
}
