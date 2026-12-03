using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Fido2NetLib;
using Fido2NetLib.Objects;
using Google.Cloud.Firestore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.WebUtilities;

[ValidateAntiForgeryToken]
[AllowAnonymous]
public class LoginModel : PageModel
{
    private const string ResetField = "reset";
    private const string CredentialIdField = "passkeyCredentialId";
    private const string PublicKeyField = "passkeyPublicKey";
    private const string UserHandleField = "passkeyUserHandle";
    private const string SignCountField = "passkeySignCount";
    private const string OptionsSessionKey = "passkey.options";
    private const string UserSessionKey = "passkey.username";
    private const string ModeSessionKey = "passkey.mode";

    private readonly FirestoreDb _db;
    private readonly IFido2 _fido2;
    private readonly ILogger<LoginModel> _logger;

    public LoginModel(FirestoreDb db, IFido2 fido2, ILogger<LoginModel> logger)
    {
        _db = db;
        _fido2 = fido2;
        _logger = logger;
    }

    [BindProperty]
    public string UserName { get; set; } = string.Empty;

    public IActionResult OnGet() => Page();

    public async Task<IActionResult> OnPostOptionsAsync(
        [FromBody] PasskeyLoginRequest? request,
        CancellationToken cancellationToken)
    {
        ClearCeremonySession();
        var userName = request?.UserName?.Trim();
        if (string.IsNullOrWhiteSpace(userName) || userName.Length > 128 || userName.Contains('/'))
        {
            return ApiError("Unable to start passkey sign-in.");
        }

        try
        {
            var userDocument = await GetUserDocumentAsync(userName, cancellationToken);
            if (userDocument is null)
            {
                return ApiError("Unable to start passkey sign-in.");
            }

            if (IsResetRequested(userDocument))
            {
                var existingPasskey = GetStoredPasskey(userDocument);
                var options = _fido2.RequestNewCredential(new RequestNewCredentialParams
                {
                    User = new Fido2User
                    {
                        Name = userName,
                        DisplayName = userName,
                        Id = GetUserHandle(userName)
                    },
                    ExcludeCredentials = existingPasskey is null
                        ? []
                        : [new PublicKeyCredentialDescriptor(existingPasskey.CredentialId)],
                    AuthenticatorSelection = new AuthenticatorSelection
                    {
                        ResidentKey = ResidentKeyRequirement.Required,
                        UserVerification = UserVerificationRequirement.Required
                    },
                    AttestationPreference = AttestationConveyancePreference.None
                });

                HttpContext.Session.SetString(OptionsSessionKey, options.ToJson());
                HttpContext.Session.SetString(UserSessionKey, userName);
                HttpContext.Session.SetString(ModeSessionKey, "register");
                return new JsonResult(new { mode = "register", options });
            }

            var passkey = GetStoredPasskey(userDocument);
            if (passkey is null)
            {
                return ApiError("Unable to start passkey sign-in.");
            }

            var assertionOptions = _fido2.GetAssertionOptions(new GetAssertionOptionsParams
            {
                AllowedCredentials = [new PublicKeyCredentialDescriptor(passkey.CredentialId)],
                UserVerification = UserVerificationRequirement.Required
            });

            HttpContext.Session.SetString(OptionsSessionKey, assertionOptions.ToJson());
            HttpContext.Session.SetString(UserSessionKey, userName);
            HttpContext.Session.SetString(ModeSessionKey, "authenticate");
            return new JsonResult(new { mode = "authenticate", options = assertionOptions });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unable to start passkey ceremony for {UserName}", userName);
            return ApiError("Unable to start passkey sign-in.", StatusCodes.Status500InternalServerError);
        }
    }

    public async Task<IActionResult> OnPostRegisterAsync(
        [FromBody] AuthenticatorAttestationRawResponse response,
        CancellationToken cancellationToken)
    {
        var ceremony = ConsumeCeremony();
        if (ceremony.Mode != "register" || ceremony.UserName is null || ceremony.Options is null)
        {
            return ApiError("Passkey registration expired. Start again.");
        }

        try
        {
            var userDocument = await GetUserDocumentAsync(ceremony.UserName, cancellationToken);
            if (userDocument is null || !IsResetRequested(userDocument))
            {
                return ApiError("Passkey reset is no longer enabled for this account.");
            }

            var options = CredentialCreateOptions.FromJson(ceremony.Options);
            IsCredentialIdUniqueToUserAsyncDelegate isUnique = async (args, token) =>
            {
                var users = await _db.Collection("acidlogins").GetSnapshotAsync(token);
                var credentialId = WebEncoders.Base64UrlEncode(args.CredentialId);
                return !users.Documents.Any(document =>
                    document.TryGetValue<string>(CredentialIdField, out var storedId) &&
                    storedId == credentialId);
            };

            var credential = await _fido2.MakeNewCredentialAsync(new MakeNewCredentialParams
            {
                AttestationResponse = response,
                OriginalOptions = options,
                IsCredentialIdUniqueToUserCallback = isUnique
            }, cancellationToken);

            var userReference = _db.Collection("acidlogins").Document(ceremony.UserName);
            var registrationSaved = await _db.RunTransactionAsync(async transaction =>
            {
                var currentUser = await transaction.GetSnapshotAsync(userReference);
                if (!currentUser.Exists || !IsResetRequested(currentUser))
                {
                    return false;
                }

                transaction.Update(userReference, new Dictionary<string, object>
                {
                    [CredentialIdField] = WebEncoders.Base64UrlEncode(credential.Id),
                    [PublicKeyField] = WebEncoders.Base64UrlEncode(credential.PublicKey),
                    [UserHandleField] = WebEncoders.Base64UrlEncode(options.User.Id),
                    [SignCountField] = (long)credential.SignCount,
                    ["passwordHash"] = FieldValue.Delete,
                    [ResetField] = false
                });
                return true;
            });

            if (!registrationSaved)
            {
                return ApiError("Passkey reset is no longer enabled for this account.");
            }

            _logger.LogInformation("Passkey registered for {UserName}", ceremony.UserName);
            return new JsonResult(new { message = "Passkey registered. Sign in with your passkey." });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Passkey registration failed for {UserName}", ceremony.UserName);
            return ApiError("Passkey registration failed. Try again.");
        }
    }

    public async Task<IActionResult> OnPostAuthenticateAsync(
        [FromBody] AuthenticatorAssertionRawResponse response,
        CancellationToken cancellationToken)
    {
        var ceremony = ConsumeCeremony();
        if (ceremony.Mode != "authenticate" || ceremony.UserName is null || ceremony.Options is null)
        {
            return ApiError("Passkey sign-in expired. Start again.");
        }

        try
        {
            var userDocument = await GetUserDocumentAsync(ceremony.UserName, cancellationToken);
            var passkey = userDocument is null ? null : GetStoredPasskey(userDocument);
            if (userDocument is null || passkey is null || IsResetRequested(userDocument))
            {
                return ApiError("Invalid passkey sign-in.");
            }

            var options = AssertionOptions.FromJson(ceremony.Options);
            var responseCredentialId = WebEncoders.Base64UrlEncode(response.RawId);
            if (responseCredentialId != WebEncoders.Base64UrlEncode(passkey.CredentialId))
            {
                return ApiError("Invalid passkey sign-in.");
            }

            IsUserHandleOwnerOfCredentialIdAsync ownsCredential = (args, _) =>
                Task.FromResult(
                    args.CredentialId.SequenceEqual(passkey.CredentialId) &&
                    args.UserHandle is not null &&
                    args.UserHandle.SequenceEqual(passkey.UserHandle));

            var result = await _fido2.MakeAssertionAsync(new MakeAssertionParams
            {
                AssertionResponse = response,
                OriginalOptions = options,
                StoredPublicKey = passkey.PublicKey,
                StoredSignatureCounter = passkey.SignCount,
                IsUserHandleOwnerOfCredentialIdCallback = ownsCredential
            }, cancellationToken);

            var userReference = _db.Collection("acidlogins").Document(ceremony.UserName);
            var counterSaved = await _db.RunTransactionAsync(async transaction =>
            {
                var currentUser = await transaction.GetSnapshotAsync(userReference);
                var currentPasskey = currentUser.Exists ? GetStoredPasskey(currentUser) : null;
                if (currentUser.Exists &&
                    !IsResetRequested(currentUser) &&
                    currentPasskey is not null &&
                    currentPasskey.CredentialId.SequenceEqual(passkey.CredentialId) &&
                    currentPasskey.SignCount == passkey.SignCount)
                {
                    transaction.Update(userReference, new Dictionary<string, object>
                    {
                        [SignCountField] = (long)result.SignCount
                    });
                    return true;
                }

                return false;
            });

            if (!counterSaved)
            {
                return ApiError("Passkey changed during sign-in. Start again.");
            }

            var claims = new List<Claim>
            {
                new(ClaimTypes.Name, ceremony.UserName)
            };
            var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
            await HttpContext.SignInAsync(
                CookieAuthenticationDefaults.AuthenticationScheme,
                new ClaimsPrincipal(identity));

            _logger.LogInformation("User {UserName} successfully signed in with a passkey", ceremony.UserName);
            return new JsonResult(new { redirectUrl = Url.Page("/Submit") });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Passkey sign-in failed for {UserName}", ceremony.UserName);
            return ApiError("Invalid passkey sign-in.");
        }
    }

    private async Task<DocumentSnapshot?> GetUserDocumentAsync(
        string userName,
        CancellationToken cancellationToken)
    {
        var snapshot = await _db.Collection("acidlogins")
            .Document(userName)
            .GetSnapshotAsync(cancellationToken);
        return snapshot.Exists ? snapshot : null;
    }

    private static bool IsResetRequested(DocumentSnapshot userDocument) =>
        userDocument.TryGetValue<bool>(ResetField, out var resetRequested) && resetRequested;

    private static StoredPasskey? GetStoredPasskey(DocumentSnapshot userDocument)
    {
        if (!userDocument.TryGetValue<string>(CredentialIdField, out var credentialId))
        {
            return null;
        }

        var signCount = userDocument.GetValue<long>(SignCountField);
        if (signCount < 0 || signCount > uint.MaxValue)
        {
            throw new InvalidDataException("Stored passkey signature counter is invalid.");
        }

        return new StoredPasskey(
            WebEncoders.Base64UrlDecode(credentialId),
            WebEncoders.Base64UrlDecode(userDocument.GetValue<string>(PublicKeyField)),
            WebEncoders.Base64UrlDecode(userDocument.GetValue<string>(UserHandleField)),
            (uint)signCount);
    }

    private static byte[] GetUserHandle(string userName) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(userName));

    private void ClearCeremonySession()
    {
        HttpContext.Session.Remove(OptionsSessionKey);
        HttpContext.Session.Remove(UserSessionKey);
        HttpContext.Session.Remove(ModeSessionKey);
    }

    private (string? Mode, string? UserName, string? Options) ConsumeCeremony()
    {
        var ceremony = (
            HttpContext.Session.GetString(ModeSessionKey),
            HttpContext.Session.GetString(UserSessionKey),
            HttpContext.Session.GetString(OptionsSessionKey));
        ClearCeremonySession();
        return ceremony;
    }

    private static JsonResult ApiError(string message, int statusCode = StatusCodes.Status400BadRequest) =>
        new(new { error = message }) { StatusCode = statusCode };

    private sealed record StoredPasskey(
        byte[] CredentialId,
        byte[] PublicKey,
        byte[] UserHandle,
        uint SignCount);
}

public sealed class PasskeyLoginRequest
{
    public string? UserName { get; set; }
}
