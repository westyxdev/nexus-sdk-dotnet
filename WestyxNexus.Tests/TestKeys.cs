namespace WestyxNexus.Tests;

/// <summary>
/// Fake credentials used by the test suite.
///
/// <para>
/// Declared once, here, rather than copy-pasted into every test class. That
/// removes eight duplicate literals and leaves a single place for the secret
/// scanner suppression - the values are structurally valid but obviously fake
/// (all-zero padding), and no environment ever accepts them.
/// </para>
/// </summary>
internal static class TestKeys
{
    /// <summary>A <c>wxs_</c> service key: full access to configs, secrets and flags.</summary>
    // nosemgrep: generic.secrets.security.detected-generic-secret.detected-generic-secret,generic.secrets.security.detected-picatic-api-key.detected-picatic-api-key -- fake all-zero test key, not a real secret
    internal const string ServiceKey = "wxs_testsecretkey0000000000000000000000000000000000000000000";

    /// <summary>A structurally valid but meaningless session JWT.</summary>
    // nosemgrep: generic.secrets.security.detected-jwt-token.detected-jwt-token -- fake token used to assert it never reaches the logs
    internal const string SessionJwt = "eyJhbGciOiJIUzI1NiJ9.LEAKED-SESSION-JWT-2c26b46b68ffc68f.sig";
}
