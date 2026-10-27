using Windows.ApplicationModel;
using Windows.Security.Authorization.AppCapabilityAccess;

namespace DarkHoney.PhoneMcpBridge.Telephony;

/// <summary>
/// Observes this process's identity and capability access without requesting
/// consent, registering a telephone app, connecting a device, or opening audio.
/// </summary>
internal sealed class PhoneCapabilityDiagnostics
{
    public PhoneCapabilityDiagnosticResult Probe()
    {
        var errors = new List<PhoneCapabilityDiagnosticError>();
        PhonePackageIdentity? packageIdentity = null;
        string? applicationId = null;
        string? appUserModelId = null;

        try
        {
            var package = Package.Current;
            packageIdentity = new(package.Id.Name, package.Id.FamilyName, package.Id.FullName);
        }
        catch (Exception exception)
        {
            errors.Add(Error("package_identity", exception));
        }

        try
        {
            var app = AppInfo.Current;
            applicationId = app.Id;
            appUserModelId = app.AppUserModelId;
        }
        catch (Exception exception)
        {
            errors.Add(Error("application_identity", exception));
        }

        var capabilities = new[]
        {
            CheckCapability("phoneLineTransportManagement"),
            CheckCapability("phoneCall")
        };

        return new(
            DateTimeOffset.UtcNow,
            Thread.CurrentThread.GetApartmentState().ToString(),
            packageIdentity,
            applicationId,
            appUserModelId,
            capabilities,
            errors);
    }

    private static PhoneCapabilityAccess CheckCapability(string name)
    {
        try
        {
            var capability = AppCapability.Create(name);
            return new(name, capability.CheckAccess().ToString(), null);
        }
        catch (Exception exception)
        {
            return new(name, "unknown", Error("capability_check", exception));
        }
    }

    private static PhoneCapabilityDiagnosticError Error(string stage, Exception exception) =>
        new(stage, exception.GetType().Name, exception.HResult.ToString("X8"));
}

internal sealed record PhoneCapabilityDiagnosticResult(
    DateTimeOffset CheckedAtUtc,
    string ApartmentState,
    PhonePackageIdentity? Package,
    string? ApplicationId,
    string? AppUserModelId,
    IReadOnlyList<PhoneCapabilityAccess> Capabilities,
    IReadOnlyList<PhoneCapabilityDiagnosticError> Errors);

internal sealed record PhonePackageIdentity(string Name, string FamilyName, string FullName);

internal sealed record PhoneCapabilityAccess(
    string Name,
    string AccessStatus,
    PhoneCapabilityDiagnosticError? Error);

internal sealed record PhoneCapabilityDiagnosticError(string Stage, string Type, string HResult);
