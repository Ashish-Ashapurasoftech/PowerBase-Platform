namespace PowerBase.Application.Common.Interfaces;

public interface IEncryptionService
{
    /// <summary>
    /// Generates a new Data Encryption Key (DEK), encrypts it using a Tenant/App derived key, and returns the ciphertext Base64.
    /// </summary>
    Task<string> GenerateAndWrapDekAsync(long tenantId, long appId, CancellationToken ct = default);

    /// <summary>
    /// Wraps the SAME Data Encryption Key under another app's derived key: unwraps <paramref name="wrappedDek"/> with
    /// <paramref name="fromAppId"/>'s key and wraps the result with <paramref name="toAppId"/>'s. Used by Copy App with data,
    /// whose copied ciphertext must stay readable in the new app without being decrypted.
    /// </summary>
    Task<string> RewrapDekAsync(string wrappedDek, long tenantId, long fromAppId, long toAppId, CancellationToken ct = default);

    /// <summary>
    /// Encrypts plaintext data using the App's unwrapped Data Encryption Key (DEK).
    /// </summary>
    Task<string> EncryptDataAsync(string plaintext, string wrappedDek, long tenantId, long appId, CancellationToken ct = default);

    /// <summary>
    /// Decrypts ciphertext data using the App's unwrapped Data Encryption Key (DEK).
    /// </summary>
    Task<string> DecryptDataAsync(string ciphertext, string wrappedDek, long tenantId, long appId, CancellationToken ct = default);
}

/// <summary>
/// An <see cref="IEncryptionService"/> that can say "this is not a ciphertext of this app's key" without throwing. A reader of
/// mixed data (legacy plaintext rows in a newly encrypted app, a row's other long strings) meets that case on every value; an
/// exception per miss costs 15-20 µs. Optional and separate so a service that only has <see cref="IEncryptionService.DecryptDataAsync"/>
/// (a test double) keeps working: callers fall back to it and catch.
/// </summary>
public interface IEncryptionTryDecrypt
{
    /// <summary>
    /// The plaintext, or <c>null</c> when <paramref name="ciphertext"/> is not a ciphertext this key produced (not Base64, too short,
    /// tampered, or sealed under another key). An empty input is returned as is, like <see cref="IEncryptionService.DecryptDataAsync"/>.
    /// Failures that are not a property of the value (key vault unreachable, a malformed wrapped DEK) still throw.
    /// </summary>
    ValueTask<string?> TryDecryptDataAsync(string ciphertext, string wrappedDek, long tenantId, long appId, CancellationToken ct = default);
}
