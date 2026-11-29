using System;

namespace DirectoryAnalyzer.Agent.Broker
{
    /// <summary>
    /// Validação local do endereço do Broker, feita antes de qualquer tentativa de rede. A condição do MSI
    /// só confere o prefixo "https://"; o serviço também lê HKLM e agentsettings.json, então a regra é
    /// aplicada de novo na partida: URI absoluta, esquema https, host presente, sem credenciais na URI,
    /// sem query nem fragmento e sem espaços.
    /// </summary>
    public static class BrokerEndpointPolicy
    {
        public static bool TryValidate(string brokerUrl, out Uri uri, out string error)
        {
            uri = null;
            if (string.IsNullOrWhiteSpace(brokerUrl))
            {
                error = "BrokerUrl ausente.";
                return false;
            }

            if (brokerUrl.Trim().Length != brokerUrl.Length || brokerUrl.IndexOfAny(new[] { ' ', '\t', '\r', '\n' }) >= 0)
            {
                error = "BrokerUrl contém espaços.";
                return false;
            }

            if (!Uri.TryCreate(brokerUrl, UriKind.Absolute, out var parsed))
            {
                error = "BrokerUrl não é uma URI absoluta válida.";
                return false;
            }

            if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal))
            {
                error = "BrokerUrl deve usar https.";
                return false;
            }

            if (string.IsNullOrEmpty(parsed.Host))
            {
                error = "BrokerUrl sem host.";
                return false;
            }

            if (!string.IsNullOrEmpty(parsed.UserInfo))
            {
                error = "BrokerUrl não pode conter credenciais.";
                return false;
            }

            if (!string.IsNullOrEmpty(parsed.Query) || !string.IsNullOrEmpty(parsed.Fragment))
            {
                error = "BrokerUrl não pode conter query nem fragmento.";
                return false;
            }

            uri = parsed;
            error = null;
            return true;
        }

        /// <summary>Devolve a URI validada ou lança <see cref="InvalidBrokerEndpointException"/> sem tocar na rede.</summary>
        public static Uri Require(string brokerUrl)
        {
            if (!TryValidate(brokerUrl, out var uri, out var error))
            {
                throw new InvalidBrokerEndpointException(error);
            }

            return uri;
        }

        /// <summary>
        /// Valida e só então chama a fábrica da conexão. Usado pelo worker para que nenhum HubConnection
        /// seja construído (e nenhuma conexão tentada) com um endereço inválido.
        /// </summary>
        public static T CreateConnection<T>(string brokerUrl, Func<Uri, T> factory)
        {
            if (factory == null)
            {
                throw new ArgumentNullException(nameof(factory));
            }

            return factory(Require(brokerUrl));
        }
    }

    public sealed class InvalidBrokerEndpointException : Exception
    {
        public InvalidBrokerEndpointException(string message)
            : base(message)
        {
        }
    }
}
