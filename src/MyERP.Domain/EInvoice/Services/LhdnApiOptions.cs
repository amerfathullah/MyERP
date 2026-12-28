namespace MyERP.EInvoice.Services;

/// <summary>
/// Endpoints of the LHDN MyInvois API, bound from the <c>LhdnApi</c> configuration section. myinvois keeps the
/// sandbox and production URLs configurable for the same reason: LHDN has moved them, and testing needs a stand-in.
/// </summary>
public class LhdnApiOptions
{
    public const string SectionName = "LhdnApi";
    public const string HttpClientName = "LhdnApi";

    public string SandboxBaseUrl { get; set; } = "https://preprod-api.myinvois.hasil.gov.my";
    public string ProductionBaseUrl { get; set; } = "https://api.myinvois.hasil.gov.my";
}
