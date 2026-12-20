using MailBridge.Core.Domain;

namespace MailBridge.Core.Abstractions;

/// <summary>Creates the provider transport for an account.</summary>
public interface IProviderTransportFactory
{
    /// <summary>The provider identifier the factory serves, for example <c>mailcom</c>.</summary>
    string ProviderId { get; }

    /// <summary>Returns the transport for an account.</summary>
    /// <param name="account">The account.</param>
    /// <returns>The transport the account is synchronised through.</returns>
    IProviderTransport Create(Account account);
}
