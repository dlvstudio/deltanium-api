using DeltaniumApi.Models;

namespace deltanium_api.Tests
{
    /// <summary>A stand-in for the user's signed request: the wallet only needs one to take a user's D (Blockers check it).</summary>
    public static class TestAuth
    {
        public static readonly SignedRequest Signed = new("POST", "/api/test", "0", "{}", "test-signature");
    }
}
