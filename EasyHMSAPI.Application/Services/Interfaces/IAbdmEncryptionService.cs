namespace EasyHMSAPI.Application.Services.Interfaces
{
    /// <summary>Encrypts PII (Aadhaar number, mobile number, OTP) with ABDM's RSA public
    /// certificate before it's sent to any ABHA API, per the ABDM integrator guide.</summary>
    public interface IAbdmEncryptionService
    {
        Task<string> EncryptAsync(string plainText, CancellationToken cancellationToken);

        /// <summary>The ABHA service's public key as base64 SubjectPublicKeyInfo, with ABDM's algorithm name, for a page that
        /// seals a value itself so the server never sees it in clear (NHCX face verification seals the Aadhaar number).</summary>
        Task<(string Spki, string Algorithm)> PublicKeyAsync(CancellationToken cancellationToken)
            => throw new System.NotSupportedException("This encryption service cannot hand out its public key.");
    }
}
