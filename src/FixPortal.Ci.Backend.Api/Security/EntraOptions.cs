namespace FixPortal.Ci.Backend.Api.Security;

// Properties are populated by Microsoft.Extensions.Configuration binding.
// ReSharper disable AutoPropertyCanBeMadeGetOnly.Global

/// <summary>
/// The Microsoft Entra app registration whose users may sign in. Optional: with both values
/// unset no token is accepted, and the admin key is the only way to the admin endpoints.
/// </summary>
public sealed class EntraOptions
{
    /// <summary>App role a signed-in user must hold to use the admin endpoints.</summary>
    public const string AdminRole = "CiAdmin";

    /// <summary>Scope an access token must carry. The app registration must expose the same name.</summary>
    public const string AccessScope = "access_as_user";

    public string TenantId { get; init; } = "";

    public string ClientId { get; init; } = "";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(TenantId) && !string.IsNullOrWhiteSpace(ClientId);

    public bool IsCompleteOrUnset() => string.IsNullOrWhiteSpace(TenantId) == string.IsNullOrWhiteSpace(ClientId);

    public bool HasValidIds() => IsUnsetOrCanonicalGuid(TenantId) && IsUnsetOrCanonicalGuid(ClientId);

    // Token claims are compared with these character by character, so any other spelling of the
    // same GUID (upper case, braces, padding) would start cleanly and then refuse every sign-in.
    private static bool IsUnsetOrCanonicalGuid(string value) =>
        string.IsNullOrWhiteSpace(value) || Guid.TryParse(value, out var id) && id.ToString() == value;
}
