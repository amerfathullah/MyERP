using System;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Xml.Linq;
using Volo.Abp.DependencyInjection;

namespace MyERP.EInvoice.Services;

/// <summary>
/// Signs UBL 2.1 invoice XML with XAdES digital signature for LHDN MyInvois API v1.1.
/// Migrated from myinvois original.py: certificate_data(), sign_data(), signed_properties_hash(),
/// ubl_extension_string(), xml_hash(), apply_signature_flow().
/// </summary>
public class InvoiceDocumentSigner : ITransientDependency
{
    /// <summary>
    /// Signs an invoice XML document using the provided PFX certificate.
    /// Returns the XML with UBLExtension containing ds:Signature (XAdES-BES).
    /// </summary>
    public string Sign(string invoiceXml, byte[] pfxBytes, string pfxPassword)
    {
        if (string.IsNullOrWhiteSpace(invoiceXml))
            throw new ArgumentException("Invoice XML cannot be empty.", nameof(invoiceXml));
        if (pfxBytes is null || pfxBytes.Length == 0)
            throw new ArgumentException("PFX certificate bytes cannot be empty.", nameof(pfxBytes));

        using var cert = X509CertificateLoader.LoadPkcs12(pfxBytes, pfxPassword, X509KeyStorageFlags.Exportable);
        var privateKey = cert.GetRSAPrivateKey()
            ?? throw new InvalidOperationException("PFX does not contain an RSA private key.");

        // Step 1: Compute canonical XML bytes and SHA-256 document hash
        var canonicalBytes = GetCanonicalXmlBytes(invoiceXml);
        var documentHash = SHA256.HashData(canonicalBytes);

        // Step 2: Build canonical single-line SignedProperties and compute its SHA-256 digest
        // per myinvois original.py: certificate_data() + signed_properties_hash()
        var signingTime = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
        var certDigestB64 = Convert.ToBase64String(SHA256.HashData(cert.RawData));
        var serialNumber = GetDecimalSerialNumber(cert);
        var (signedPropertiesXml, signedPropertiesHashB64) = ComputeCanonicalSignedPropertiesHash(
            signingTime, certDigestB64, cert.IssuerName.Name, serialNumber);
        var signedPropertiesHash = Convert.FromBase64String(signedPropertiesHashB64);

        // Step 3: Sign canonical XML bytes once with RSA-SHA256 (per myinvois original.py sign_data)
        var signatureValue = SignData(privateKey, canonicalBytes);

        // Step 4: Build UBLExtension with full ds:Signature block
        var signatureExtension = BuildUblExtension(
            documentHash, signedPropertiesHash, signatureValue, cert, signedPropertiesXml);

        // Step 5: Inject UBLExtension and cac:Signature reference into the invoice XML
        return InjectSignature(invoiceXml, signatureExtension);
    }

    /// <summary>
    /// Compute SHA-256 hash of the invoice XML (canonical form).
    /// </summary>
    public byte[] ComputeXmlHash(string xml)
    {
        return SHA256.HashData(GetCanonicalXmlBytes(xml));
    }

    private static byte[] GetCanonicalXmlBytes(string xml)
    {
        var canonicalXml = xml.Replace("\r\n", "\n").Trim();
        return Encoding.UTF8.GetBytes(canonicalXml);
    }

    /// <summary>
    /// Converts the certificate's serial number to a base-10 decimal integer string as required
    /// by XMLDSig <c>ds:X509SerialNumber</c> (<c>xs:integer</c>) and LHDN MyInvois XAdES v1.1.
    /// </summary>
    public static string GetDecimalSerialNumber(X509Certificate2 cert)
    {
        // .NET GetSerialNumber() returns little-endian unsigned bytes
        var serialBytes = cert.GetSerialNumber();
        return new BigInteger(serialBytes, isUnsigned: true, isBigEndian: false)
            .ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// RSA-SHA256 sign the given data.
    /// </summary>
    private static byte[] SignData(RSA privateKey, byte[] data)
    {
        return privateKey.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    /// <summary>
    /// Build XAdES SignedProperties XML element with signing time, cert digest, issuer info.
    /// </summary>
    private static string BuildSignedProperties(X509Certificate2 cert)
    {
        var signingTime = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
        var certDigest = Convert.ToBase64String(SHA256.HashData(cert.RawData));
        var issuerName = EscapeXmlText(cert.IssuerName.Name);
        var serialNumber = GetDecimalSerialNumber(cert);

        return $@"<xades:SignedProperties Id=""id-xades-signed-props"">
  <xades:SignedSignatureProperties>
    <xades:SigningTime>{signingTime}</xades:SigningTime>
    <xades:SigningCertificate>
      <xades:Cert>
        <xades:CertDigest>
          <ds:DigestMethod Algorithm=""http://www.w3.org/2001/04/xmlenc#sha256""/>
          <ds:DigestValue>{certDigest}</ds:DigestValue>
        </xades:CertDigest>
        <xades:IssuerSerial>
          <ds:X509IssuerName>{issuerName}</ds:X509IssuerName>
          <ds:X509SerialNumber>{serialNumber}</ds:X509SerialNumber>
        </xades:IssuerSerial>
      </xades:Cert>
    </xades:SigningCertificate>
  </xades:SignedSignatureProperties>
</xades:SignedProperties>";
    }

    /// <summary>
    /// Build full UBL Extension containing ds:Signature with XAdES SignedProperties.
    /// </summary>
    private static string BuildUblExtension(
        byte[] documentHash, byte[] signedPropertiesHash, byte[] signatureValue,
        X509Certificate2 cert, string signedPropertiesXml)
    {
        var docHashB64 = Convert.ToBase64String(documentHash);
        var propHashB64 = Convert.ToBase64String(signedPropertiesHash);
        var sigValueB64 = Convert.ToBase64String(signatureValue);
        var certB64 = Convert.ToBase64String(cert.RawData);

        return $@"<ext:UBLExtension>
  <ext:ExtensionURI>urn:oasis:names:specification:ubl:dsig:enveloped:xades</ext:ExtensionURI>
  <ext:ExtensionContent>
    <sig:UBLDocumentSignatures>
      <sac:SignatureInformation>
        <cbc:ID>urn:oasis:names:specification:ubl:signature:1</cbc:ID>
        <sbc:ReferencedSignatureID>urn:oasis:names:specification:ubl:signature:Invoice</sbc:ReferencedSignatureID>
        <ds:Signature Id=""signature"">
          <ds:SignedInfo>
            <ds:CanonicalizationMethod Algorithm=""http://www.w3.org/2006/12/xml-c14n11""/>
            <ds:SignatureMethod Algorithm=""http://www.w3.org/2001/04/xmldsig-more#rsa-sha256""/>
            <ds:Reference Id=""id-doc-signed-data"" URI="""">
              <ds:Transforms>
                <ds:Transform Algorithm=""http://www.w3.org/TR/1999/REC-xpath-19991116"">
                  <ds:XPath>not(//ancestor-or-self::ext:UBLExtensions)</ds:XPath>
                </ds:Transform>
                <ds:Transform Algorithm=""http://www.w3.org/TR/1999/REC-xpath-19991116"">
                  <ds:XPath>not(//ancestor-or-self::cac:Signature)</ds:XPath>
                </ds:Transform>
                <ds:Transform Algorithm=""http://www.w3.org/2006/12/xml-c14n11""/>
              </ds:Transforms>
              <ds:DigestMethod Algorithm=""http://www.w3.org/2001/04/xmlenc#sha256""/>
              <ds:DigestValue>{docHashB64}</ds:DigestValue>
            </ds:Reference>
            <ds:Reference Type=""http://www.w3.org/2000/09/xmldsig#SignatureProperties"" URI=""#id-xades-signed-props"">
              <ds:DigestMethod Algorithm=""http://www.w3.org/2001/04/xmlenc#sha256""/>
              <ds:DigestValue>{propHashB64}</ds:DigestValue>
            </ds:Reference>
          </ds:SignedInfo>
          <ds:SignatureValue>{sigValueB64}</ds:SignatureValue>
          <ds:KeyInfo>
            <ds:X509Data>
              <ds:X509Certificate>{certB64}</ds:X509Certificate>
            </ds:X509Data>
          </ds:KeyInfo>
          <ds:Object>
            <xades:QualifyingProperties Target=""signature"">
              {signedPropertiesXml}
            </xades:QualifyingProperties>
          </ds:Object>
        </ds:Signature>
      </sac:SignatureInformation>
    </sig:UBLDocumentSignatures>
  </ext:ExtensionContent>
</ext:UBLExtension>";
    }

    /// <summary>
    /// Inject the signature extension into the invoice XML (before the main content).
    /// </summary>
    private static string InjectSignature(string invoiceXml, string signatureExtension)
    {
        // Insert UBLExtensions block after the opening Invoice tag
        var extensionsBlock = $@"<ext:UBLExtensions xmlns:ext=""urn:oasis:names:specification:ubl:schema:xsd:CommonExtensionComponents-2"" xmlns:sig=""urn:oasis:names:specification:ubl:schema:xsd:CommonSignatureComponents-2"" xmlns:sac=""urn:oasis:names:specification:ubl:schema:xsd:SignatureAggregateComponents-2"" xmlns:sbc=""urn:oasis:names:specification:ubl:schema:xsd:SignatureBasicComponents-2"" xmlns:ds=""http://www.w3.org/2000/09/xmldsig#"" xmlns:xades=""http://uri.etsi.org/01903/v1.3.2#"">
  {signatureExtension}
</ext:UBLExtensions>";

        // Find insertion point — after the root <Invoice ...> opening tag,
        // skipping any leading XML declaration (<?xml ...?>) or comments (<!-- ... -->).
        var searchStart = 0;
        while (searchStart < invoiceXml.Length)
        {
            var openIdx = invoiceXml.IndexOf('<', searchStart);
            if (openIdx < 0)
                throw new InvalidOperationException("Invoice XML does not contain a root opening tag.");

            if (invoiceXml.AsSpan(openIdx).StartsWith("<!--", StringComparison.Ordinal))
            {
                var commentEnd = invoiceXml.IndexOf("-->", openIdx + 4, StringComparison.Ordinal);
                if (commentEnd < 0)
                    throw new InvalidOperationException("Invoice XML contains an unterminated comment.");
                searchStart = commentEnd + 3;
                continue;
            }

            if (openIdx + 1 < invoiceXml.Length && invoiceXml[openIdx + 1] == '?')
            {
                var piEnd = invoiceXml.IndexOf("?>", openIdx + 2, StringComparison.Ordinal);
                if (piEnd < 0)
                    throw new InvalidOperationException("Invoice XML contains an unterminated processing instruction.");
                searchStart = piEnd + 2;
                continue;
            }

            if (openIdx + 1 < invoiceXml.Length && invoiceXml[openIdx + 1] == '!')
            {
                var declEnd = invoiceXml.IndexOf('>', openIdx + 2);
                if (declEnd < 0)
                    throw new InvalidOperationException("Invoice XML contains an unterminated declaration.");
                searchStart = declEnd + 1;
                continue;
            }

            var tagEndIdx = invoiceXml.IndexOf('>', openIdx + 1);
            if (tagEndIdx < 0)
                throw new InvalidOperationException("Invoice XML root opening tag is malformed.");

            var withExtensions = invoiceXml.Insert(tagEndIdx + 1, extensionsBlock);

            // Inject UBL <cac:Signature> reference element before <cac:AccountingSupplierParty>
            // per myinvois original.py & LHDN XAdES v1.1 specification (when cac namespace is present).
            const string supplierPartyTag = "<cac:AccountingSupplierParty";
            var supplierIdx = withExtensions.IndexOf(supplierPartyTag, StringComparison.Ordinal);
            if (supplierIdx >= 0 && !withExtensions.Contains("<cac:Signature>", StringComparison.Ordinal))
            {
                const string cacSignatureBlock =
                    "<cac:Signature>" +
                    "<cbc:ID>urn:oasis:names:specification:ubl:signature:Invoice</cbc:ID>" +
                    "<cbc:SignatureMethod>urn:oasis:names:specification:ubl:dsig:enveloped:xades</cbc:SignatureMethod>" +
                    "</cac:Signature>";
                return withExtensions.Insert(supplierIdx, cacSignatureBlock);
            }

            return withExtensions;
        }

        throw new InvalidOperationException("Invoice XML does not contain a root opening tag.");
    }

    private static byte[] ComputeSha256(string input)
    {
        return SHA256.HashData(Encoding.UTF8.GetBytes(input));
    }

    /// <summary>
    /// Escapes XML text content so characters like <c>&amp;</c>, <c>&lt;</c>, and <c>&gt;</c>
    /// in X.509 issuer distinguished names never produce malformed XML.
    /// </summary>
    public static string EscapeXmlText(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        return System.Security.SecurityElement.Escape(value) ?? string.Empty;
    }

    /// <summary>
    /// Formats an X.509 issuer RFC 4514 string with comma-space separation (<c>", "</c>)
    /// per myinvois <c>original.py: certificate_data()</c> for LHDN XAdES v1.1 <c>ds:X509IssuerName</c>.
    /// </summary>
    public static string FormatRfc4514IssuerName(string rawRfc4514IssuerName)
    {
        if (string.IsNullOrWhiteSpace(rawRfc4514IssuerName))
            return string.Empty;

        var parts = rawRfc4514IssuerName.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return string.Join(", ", parts);
    }

    /// <summary>
    /// Builds the canonical single-line XAdES <c>SignedProperties</c> XML with explicit
    /// <c>xmlns:xades</c> and <c>xmlns:ds</c> attributes and computes its Base64 SHA-256 digest
    /// per myinvois <c>original.py: signed_properties_hash()</c>.
    /// </summary>
    public static (string CanonicalXml, string Base64Sha256Hash) ComputeCanonicalSignedPropertiesHash(
        string signingTimeUtc,
        string certDigestBase64,
        string formattedIssuerName,
        string decimalSerialNumber)
    {
        var issuer = EscapeXmlText(FormatRfc4514IssuerName(formattedIssuerName));
        var singleLineXml =
            $"<xades:SignedProperties Id=\"id-xades-signed-props\" xmlns:xades=\"http://uri.etsi.org/01903/v1.3.2#\">" +
            $"<xades:SignedSignatureProperties>" +
            $"<xades:SigningTime>{signingTimeUtc}</xades:SigningTime>" +
            $"<xades:SigningCertificate><xades:Cert>" +
            $"<xades:CertDigest>" +
            $"<ds:DigestMethod Algorithm=\"http://www.w3.org/2001/04/xmlenc#sha256\" xmlns:ds=\"http://www.w3.org/2000/09/xmldsig#\"></ds:DigestMethod>" +
            $"<ds:DigestValue xmlns:ds=\"http://www.w3.org/2000/09/xmldsig#\">{certDigestBase64}</ds:DigestValue>" +
            $"</xades:CertDigest>" +
            $"<xades:IssuerSerial>" +
            $"<ds:X509IssuerName xmlns:ds=\"http://www.w3.org/2000/09/xmldsig#\">{issuer}</ds:X509IssuerName>" +
            $"<ds:X509SerialNumber xmlns:ds=\"http://www.w3.org/2000/09/xmldsig#\">{decimalSerialNumber}</ds:X509SerialNumber>" +
            $"</xades:IssuerSerial>" +
            $"</xades:Cert></xades:SigningCertificate>" +
            $"</xades:SignedSignatureProperties></xades:SignedProperties>";

        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(singleLineXml));
        return (singleLineXml, Convert.ToBase64String(hashBytes));
    }
}
