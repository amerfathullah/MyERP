using System.Threading.Tasks;
using MyERP.EInvoice;
using MyERP.EInvoice.Services;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP.EInvoice;

/// <summary>
/// Verifies MyInvois search_taxpayer.py / taxpayerlogin.py token auto-fetch and 401/500 retry semantics.
/// </summary>
public class TaxpayerValidationTokenRefreshTests
{
    [Fact]
    public async Task ValidateTaxpayerAsync_AutoFetchesToken_WhenAccessTokenIsMissing()
    {
        var apiClient = Substitute.For<ILhdnApiClient>();
        var settings = Substitute.For<ISettingProvider>();

        settings.GetOrNullAsync("EInvoice.Environment").Returns("Sandbox");
        settings.GetOrNullAsync("EInvoice.AccessToken").Returns((string?)null);
        settings.GetOrNullAsync("EInvoice.ClientId").Returns("cid");
        settings.GetOrNullAsync("EInvoice.ClientSecret").Returns("csecret");

        apiClient.GetAccessTokenAsync("cid", "csecret", LhdnEnvironment.Sandbox).Returns("fresh-token");
        apiClient.SearchTaxpayerAsync("fresh-token", "BRN", "202001012345", LhdnEnvironment.Sandbox, null)
            .Returns(new LhdnTaxpayerSearchResponse { IsFound = true, StatusCode = 200, Tin = "C1234567890" });

        var svc = new TaxpayerValidationService(apiClient, settings);
        var result = await svc.ValidateTaxpayerAsync("BRN", "202001012345");

        result.IsFound.ShouldBeTrue();
        result.Tin.ShouldBe("C1234567890");
        await apiClient.Received(1).GetAccessTokenAsync("cid", "csecret", LhdnEnvironment.Sandbox);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(500)]
    public async Task ValidateTaxpayerAsync_RefreshesTokenAndRetriesOnce_On401Or500(int failStatus)
    {
        var apiClient = Substitute.For<ILhdnApiClient>();
        var settings = Substitute.For<ISettingProvider>();

        settings.GetOrNullAsync("EInvoice.Environment").Returns("Production");
        settings.GetOrNullAsync("EInvoice.AccessToken").Returns("expired-token");
        settings.GetOrNullAsync("EInvoice.ClientId").Returns("cid");
        settings.GetOrNullAsync("EInvoice.ClientSecret").Returns("csecret");

        apiClient.SearchTaxpayerAsync("expired-token", "BRN", "202001012345", LhdnEnvironment.Production, null)
            .Returns(new LhdnTaxpayerSearchResponse { IsFound = false, StatusCode = failStatus, ErrorMessage = "Unauthorized" });
        apiClient.GetAccessTokenAsync("cid", "csecret", LhdnEnvironment.Production).Returns("new-token");
        apiClient.SearchTaxpayerAsync("new-token", "BRN", "202001012345", LhdnEnvironment.Production, null)
            .Returns(new LhdnTaxpayerSearchResponse { IsFound = true, StatusCode = 200, Tin = "C9999999999" });

        var svc = new TaxpayerValidationService(apiClient, settings);
        var result = await svc.ValidateTaxpayerAsync("BRN", "202001012345");

        result.IsFound.ShouldBeTrue();
        result.Tin.ShouldBe("C9999999999");
        await apiClient.Received(1).GetAccessTokenAsync("cid", "csecret", LhdnEnvironment.Production);
    }

    [Fact]
    public async Task ValidateTaxpayerAsync_ThrowsUserFriendly_WhenNoTokenAndNoClientCredentials()
    {
        var apiClient = Substitute.For<ILhdnApiClient>();
        var settings = Substitute.For<ISettingProvider>();

        settings.GetOrNullAsync("EInvoice.Environment").Returns("Sandbox");
        settings.GetOrNullAsync("EInvoice.AccessToken").Returns((string?)null);
        settings.GetOrNullAsync("EInvoice.ClientId").Returns((string?)null);
        settings.GetOrNullAsync("EInvoice.ClientSecret").Returns((string?)null);

        var svc = new TaxpayerValidationService(apiClient, settings);
        await Should.ThrowAsync<UserFriendlyException>(() => svc.ValidateTaxpayerAsync("BRN", "202001012345"));
    }

    [Theory]
    [InlineData(401)]
    [InlineData(500)]
    public async Task EInvoiceService_CancelAsync_RefreshesTokenAndRetriesOnce_On401Or500(int failStatus)
    {
        var apiClient = Substitute.For<ILhdnApiClient>();
        var submissionRepo = Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.EInvoice.Entities.EInvoiceSubmission, System.Guid>>();
        var successLogRepo = Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.EInvoice.Entities.LhdnSuccessLog, System.Guid>>();
        var subId = System.Guid.NewGuid();
        var submission = new MyERP.EInvoice.Entities.EInvoiceSubmission(
            subId, System.Guid.NewGuid(), "SalesInvoice", System.Guid.NewGuid());
        submission.MarkAccepted("SUB-UID-1", "DOC-UUID-1", "LONG-1", null, "{}");

        submissionRepo.GetAsync(subId).Returns(submission);
        apiClient.CancelDocumentAsync("expired-token", "DOC-UUID-1", "Mistake", LhdnEnvironment.Sandbox)
            .Returns(new LhdnCancelResponse { IsSuccess = false, StatusCode = failStatus, ErrorMessage = "Expired" });
        apiClient.CancelDocumentAsync("refreshed-token", "DOC-UUID-1", "Mistake", LhdnEnvironment.Sandbox)
            .Returns(new LhdnCancelResponse { IsSuccess = true, StatusCode = 200 });

        var svc = new EInvoiceService(apiClient, submissionRepo, successLogRepo);
        var refreshCalls = 0;
        var cancelled = await svc.CancelAsync(
            subId, "Mistake", "expired-token", LhdnEnvironment.Sandbox,
            refreshTokenAsync: () => { refreshCalls++; return Task.FromResult<string?>("refreshed-token"); });

        cancelled.Status.ShouldBe("Cancelled");
        refreshCalls.ShouldBe(1);
        await apiClient.Received(1).CancelDocumentAsync("refreshed-token", "DOC-UUID-1", "Mistake", LhdnEnvironment.Sandbox);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(500)]
    public async Task EInvoiceService_SubmitAsync_RefreshesTokenAndRetriesOnce_On401Or500(int failStatus)
    {
        var apiClient = Substitute.For<ILhdnApiClient>();
        var submissionRepo = Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.EInvoice.Entities.EInvoiceSubmission, System.Guid>>();
        var successLogRepo = Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.EInvoice.Entities.LhdnSuccessLog, System.Guid>>();

        apiClient.SubmitDocumentAsync("expired-token", "<Invoice/>", LhdnEnvironment.Sandbox)
            .Returns(new LhdnSubmissionResponse { IsSuccess = false, StatusCode = failStatus, ErrorMessage = "Expired" });
        apiClient.SubmitDocumentAsync("fresh-token", "<Invoice/>", LhdnEnvironment.Sandbox)
            .Returns(new LhdnSubmissionResponse
            {
                IsSuccess = true,
                StatusCode = 202,
                SubmissionUid = "SUB-1",
                DocumentUuid = "UUID-1",
                LongId = "LONG-1",
                RawJson = "{}"
            });

        var svc = new EInvoiceService(apiClient, submissionRepo, successLogRepo);
        var refreshCalls = 0;
        var sub = await svc.SubmitAsync(
            System.Guid.NewGuid(), "SalesInvoice", System.Guid.NewGuid(), "<Invoice/>",
            "expired-token", LhdnEnvironment.Sandbox,
            refreshTokenAsync: () => { refreshCalls++; return Task.FromResult<string?>("fresh-token"); });

        sub.Status.ShouldBe("Submitted");
        sub.DocumentUuid.ShouldBe("UUID-1");
        sub.QrCodeUrl.ShouldBe("https://preprod.myinvois.hasil.gov.my/UUID-1/share/LONG-1");
        refreshCalls.ShouldBe(1);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(500)]
    public async Task EInvoiceService_RefreshStatusAsync_RetriesOn401Or500_AndBuildsQrUrl(int failStatus)
    {
        var apiClient = Substitute.For<ILhdnApiClient>();
        var submissionRepo = Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.EInvoice.Entities.EInvoiceSubmission, System.Guid>>();
        var successLogRepo = Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.EInvoice.Entities.LhdnSuccessLog, System.Guid>>();
        var subId = System.Guid.NewGuid();
        var submission = new MyERP.EInvoice.Entities.EInvoiceSubmission(
            subId, System.Guid.NewGuid(), "SalesInvoice", System.Guid.NewGuid())
        {
            SubmissionUid = "SUB-UID-99",
            Status = "Pending"
        };

        submissionRepo.GetAsync(subId).Returns(submission);
        apiClient.GetDocumentStatusAsync("expired-token", "SUB-UID-99", LhdnEnvironment.Production)
            .Returns(new LhdnStatusResponse { IsSuccess = false, StatusCode = failStatus, Status = "Unknown", ErrorMessage = "Unauthorized" });
        apiClient.GetDocumentStatusAsync("fresh-token", "SUB-UID-99", LhdnEnvironment.Production)
            .Returns(new LhdnStatusResponse
            {
                IsSuccess = true,
                StatusCode = 200,
                Status = "Valid",
                DocumentUuid = "UUID-99",
                LongId = "LONG-99"
            });

        var svc = new EInvoiceService(apiClient, submissionRepo, successLogRepo);
        var updated = await svc.RefreshStatusAsync(
            subId, "expired-token", LhdnEnvironment.Production,
            refreshTokenAsync: () => Task.FromResult<string?>("fresh-token"));

        updated.Status.ShouldBe("Valid");
        updated.ValidatedAt.ShouldNotBeNull();
        updated.QrCodeUrl.ShouldBe("https://myinvois.hasil.gov.my/UUID-99/share/LONG-99");
    }

    [Fact]
    public async Task LhdnApiClient_SubmitDocumentAsync_MarksRejected202PayloadAsFailure()
    {
        var handler = new StubHttpMessageHandler(System.Net.HttpStatusCode.Accepted,
            """{"submissionUid":"SUB-REJ","acceptedDocuments":[],"rejectedDocuments":[{"invoiceCodeNumber":"INV-1","error":{"code":"CF321","message":"Invalid TIN"}}]}""");
        var httpClient = new System.Net.Http.HttpClient(handler);
        var factory = Substitute.For<System.Net.Http.IHttpClientFactory>();
        factory.CreateClient("LhdnApi").Returns(httpClient);
        var logger = Substitute.For<Microsoft.Extensions.Logging.ILogger<LhdnApiClient>>();

        var client = new LhdnApiClient(factory, logger);
        var res = await client.SubmitDocumentAsync("tok", "<Invoice/>", LhdnEnvironment.Sandbox);

        res.IsSuccess.ShouldBeFalse();
        res.StatusCode.ShouldBe(202);
        res.ErrorMessage.ShouldBe("Invalid TIN");
    }

    [Fact]
    public async Task LhdnApiClient_ValidateTaxpayerTinAsync_ReturnsValidOn200AndInvalidOn404()
    {
        var okHandler = new StubHttpMessageHandler(System.Net.HttpStatusCode.OK, "");
        var okFactory = Substitute.For<System.Net.Http.IHttpClientFactory>();
        okFactory.CreateClient("LhdnApi").Returns(new System.Net.Http.HttpClient(okHandler));
        var client = new LhdnApiClient(okFactory, Substitute.For<Microsoft.Extensions.Logging.ILogger<LhdnApiClient>>());

        var validRes = await client.ValidateTaxpayerTinAsync("tok", "C2584563200", "BRN", "202001012345", LhdnEnvironment.Sandbox);
        validRes.IsValid.ShouldBeTrue();
        validRes.StatusCode.ShouldBe(200);
        okHandler.LastRequestUri.ShouldContain("/api/v1.0/taxpayer/validate/C2584563200?idType=BRN&idValue=202001012345");

        var notFoundHandler = new StubHttpMessageHandler(System.Net.HttpStatusCode.NotFound, """{"error":"Not found"}""");
        var nfFactory = Substitute.For<System.Net.Http.IHttpClientFactory>();
        nfFactory.CreateClient("LhdnApi").Returns(new System.Net.Http.HttpClient(notFoundHandler));
        var nfClient = new LhdnApiClient(nfFactory, Substitute.For<Microsoft.Extensions.Logging.ILogger<LhdnApiClient>>());

        var invalidRes = await nfClient.ValidateTaxpayerTinAsync("tok", "C0000000000", "BRN", "999", LhdnEnvironment.Sandbox);
        invalidRes.IsValid.ShouldBeFalse();
        invalidRes.StatusCode.ShouldBe(404);
    }

    [Fact]
    public async Task LhdnApiClient_RejectDocumentAsync_SendsRejectedStatusPayload()
    {
        var handler = new StubHttpMessageHandler(System.Net.HttpStatusCode.OK, """{"uuid":"DOC-1","status":"Rejected"}""");
        var factory = Substitute.For<System.Net.Http.IHttpClientFactory>();
        factory.CreateClient("LhdnApi").Returns(new System.Net.Http.HttpClient(handler));
        var client = new LhdnApiClient(factory, Substitute.For<Microsoft.Extensions.Logging.ILogger<LhdnApiClient>>());

        var res = await client.RejectDocumentAsync("tok", "DOC-1", "Incorrect unit price", LhdnEnvironment.Sandbox);
        res.IsSuccess.ShouldBeTrue();
        handler.LastRequestUri.ShouldContain("/api/v1.0/documents/state/DOC-1/state");
        handler.LastRequestBody.ShouldContain("\"status\":\"rejected\"");
        handler.LastRequestBody.ShouldContain("Incorrect unit price");
    }

    [Fact]
    public async Task EInvoiceService_RejectAsync_MarksBuyerRejectedAndEnforces72hWindow()
    {
        var apiClient = Substitute.For<ILhdnApiClient>();
        var submissionRepo = Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.EInvoice.Entities.EInvoiceSubmission, System.Guid>>();
        var successLogRepo = Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.EInvoice.Entities.LhdnSuccessLog, System.Guid>>();
        var subId = System.Guid.NewGuid();
        var submission = new MyERP.EInvoice.Entities.EInvoiceSubmission(subId, System.Guid.NewGuid(), "PurchaseInvoice", System.Guid.NewGuid());
        submission.MarkAccepted("SUB-1", "UUID-REJ-1", "LONG-1", null, "{}");
        submission.Status = EInvoiceConsts.ValidStatus;

        submissionRepo.GetAsync(subId).Returns(submission);
        apiClient.RejectDocumentAsync("expired", "UUID-REJ-1", "Wrong tax", LhdnEnvironment.Sandbox)
            .Returns(new LhdnCancelResponse { IsSuccess = false, StatusCode = 401, ErrorMessage = "Unauthorized" });
        apiClient.RejectDocumentAsync("fresh", "UUID-REJ-1", "Wrong tax", LhdnEnvironment.Sandbox)
            .Returns(new LhdnCancelResponse { IsSuccess = true, StatusCode = 200, RawJson = """{"status":"Rejected"}""" });

        var svc = new EInvoiceService(apiClient, submissionRepo, successLogRepo);
        var rejected = await svc.RejectAsync(subId, "Wrong tax", "expired", LhdnEnvironment.Sandbox,
            refreshTokenAsync: () => Task.FromResult<string?>("fresh"));

        rejected.Status.ShouldBe("Rejected");
        rejected.Reason.ShouldBe("Wrong tax");

        // Expired window (>72h) throws LhdnCancellationWindowExpired
        var oldId = System.Guid.NewGuid();
        var oldSub = new MyERP.EInvoice.Entities.EInvoiceSubmission(oldId, System.Guid.NewGuid(), "PurchaseInvoice", System.Guid.NewGuid())
        {
            DocumentUuid = "UUID-OLD",
            Status = EInvoiceConsts.ValidStatus,
            SubmittedAt = System.DateTime.UtcNow.AddHours(-73),
        };
        submissionRepo.GetAsync(oldId).Returns(oldSub);
        var ex = await Should.ThrowAsync<Volo.Abp.BusinessException>(() =>
            svc.RejectAsync(oldId, "Too late", "fresh", LhdnEnvironment.Sandbox));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.LhdnCancellationWindowExpired);
    }

    [Fact]
    public async Task LhdnApiClient_GetRecentDocumentsAsync_ParsesInboundPortalDocumentsAndBuildsQrUrl()
    {
        var payload = """
            {
              "result": [
                {
                  "uuid": "UUID-REC-1",
                  "submissionUID": "SUB-REC-1",
                  "longId": "LONG-REC-1",
                  "internalId": "SUP-INV-2026-01",
                  "typeName": "invoice",
                  "issuerTin": "C1111111100",
                  "issuerName": "Supplier Sdn Bhd",
                  "receiverId": "C2222222200",
                  "receiverName": "My Company Sdn Bhd",
                  "totalExcludingTax": 500.00,
                  "totalPayableAmount": 530.00,
                  "status": "Valid",
                  "direction": "Received"
                }
              ],
              "metadata": { "totalCount": 1 }
            }
            """;
        var handler = new StubHttpMessageHandler(System.Net.HttpStatusCode.OK, payload);
        var factory = Substitute.For<System.Net.Http.IHttpClientFactory>();
        factory.CreateClient("LhdnApi").Returns(new System.Net.Http.HttpClient(handler));
        var client = new LhdnApiClient(factory, Substitute.For<Microsoft.Extensions.Logging.ILogger<LhdnApiClient>>());

        var res = await client.GetRecentDocumentsAsync("tok", LhdnEnvironment.Sandbox, pageNo: 1, pageSize: 20, direction: "Received", status: "Valid");

        res.IsSuccess.ShouldBeTrue();
        res.TotalCount.ShouldBe(1);
        res.Documents.Count.ShouldBe(1);
        res.Documents[0].Uuid.ShouldBe("UUID-REC-1");
        res.Documents[0].InternalId.ShouldBe("SUP-INV-2026-01");
        res.Documents[0].Direction.ShouldBe("Received");
        res.Documents[0].TotalPayableAmount.ShouldBe(530m);
        res.Documents[0].QrCodeUrl.ShouldBe("https://preprod.myinvois.hasil.gov.my/UUID-REC-1/share/LONG-REC-1");
        handler.LastRequestUri.ShouldContain("/api/v1.0/documents/recent?pageNo=1&pageSize=20&direction=Received&status=Valid");
    }

    [Fact]
    public async Task LhdnApiClient_GetDocumentRawAsync_ReturnsRawValidatedDocument()
    {
        var payload = """{"uuid":"UUID-RAW-1","internalId":"INV-RAW-1","status":"Valid","document":"<Invoice/>"}""";
        var handler = new StubHttpMessageHandler(System.Net.HttpStatusCode.OK, payload);
        var factory = Substitute.For<System.Net.Http.IHttpClientFactory>();
        factory.CreateClient("LhdnApi").Returns(new System.Net.Http.HttpClient(handler));
        var client = new LhdnApiClient(factory, Substitute.For<Microsoft.Extensions.Logging.ILogger<LhdnApiClient>>());

        var res = await client.GetDocumentRawAsync("tok", "UUID-RAW-1", LhdnEnvironment.Sandbox);
        res.IsSuccess.ShouldBeTrue();
        res.Uuid.ShouldBe("UUID-RAW-1");
        res.InternalId.ShouldBe("INV-RAW-1");
        res.Document.ShouldBe("<Invoice/>");
        handler.LastRequestUri.ShouldContain("/api/v1.0/documents/UUID-RAW-1/raw");
    }

    [Fact]
    public async Task LhdnApiClient_SearchDocumentsAsync_BuildsSearchQueryAndParsesResults()
    {
        var body = """
        {
          "metadata": { "totalCount": 1 },
          "result": [
            {
              "uuid": "UUID-SEARCH-1",
              "longId": "LONG-SEARCH-1",
              "internalId": "SI-2026-0088",
              "direction": "Sent",
              "status": "Valid",
              "totalPayableAmount": 250.50
            }
          ]
        }
        """;
        var handler = new StubHttpMessageHandler(System.Net.HttpStatusCode.OK, body);
        var factory = Substitute.For<System.Net.Http.IHttpClientFactory>();
        factory.CreateClient("LhdnApi").Returns(new System.Net.Http.HttpClient(handler));
        var client = new LhdnApiClient(factory, Substitute.For<Microsoft.Extensions.Logging.ILogger<LhdnApiClient>>());

        var res = await client.SearchDocumentsAsync("tok", new LhdnSearchDocumentsRequest
        {
            Direction = "Sent",
            DocumentType = "01",
            SubmissionDateFrom = new System.DateTime(2026, 1, 1, 0, 0, 0, System.DateTimeKind.Utc),
            SubmissionDateTo = new System.DateTime(2026, 1, 31, 23, 59, 59, System.DateTimeKind.Utc),
            PageNo = 1,
            PageSize = 50,
        }, LhdnEnvironment.Sandbox);

        res.IsSuccess.ShouldBeTrue();
        res.TotalCount.ShouldBe(1);
        res.Documents.Count.ShouldBe(1);
        res.Documents[0].Uuid.ShouldBe("UUID-SEARCH-1");
        res.Documents[0].QrCodeUrl.ShouldBe("https://preprod.myinvois.hasil.gov.my/UUID-SEARCH-1/share/LONG-SEARCH-1");
        handler.LastRequestUri.ShouldContain("/api/v1.0/documents/search?");
        handler.LastRequestUri.ShouldContain("documentType=01");
        handler.LastRequestUri.ShouldContain("direction=Sent");
        handler.LastRequestUri.ShouldContain("submissionDateFrom=2026-01-01");
    }

    [Fact]
    public async Task LhdnApiClient_GetDocumentDetailsAsync_ParsesValidationStepsAndInnerErrors()
    {
        var body = """
        {
          "uuid": "UUID-DET-1",
          "submissionUID": "SUB-DET-1",
          "longId": "LONG-DET-1",
          "internalId": "SI-2026-0099",
          "status": "Invalid",
          "validationResults": {
            "validationSteps": [
              { "name": "Structure Validator", "status": "Valid" },
              {
                "name": "Taxpayer Validator",
                "status": "Invalid",
                "error": {
                  "message": "Invalid taxpayer",
                  "innerError": [{ "message": "Buyer TIN C999 does not exist" }]
                }
              }
            ]
          }
        }
        """;
        var handler = new StubHttpMessageHandler(System.Net.HttpStatusCode.OK, body);
        var factory = Substitute.For<System.Net.Http.IHttpClientFactory>();
        factory.CreateClient("LhdnApi").Returns(new System.Net.Http.HttpClient(handler));
        var client = new LhdnApiClient(factory, Substitute.For<Microsoft.Extensions.Logging.ILogger<LhdnApiClient>>());

        var res = await client.GetDocumentDetailsAsync("tok", "UUID-DET-1", LhdnEnvironment.Sandbox);

        res.IsSuccess.ShouldBeTrue();
        res.Status.ShouldBe("Invalid");
        res.ValidationSteps.Count.ShouldBe(2);
        res.ValidationSteps[0].Name.ShouldBe("Structure Validator");
        res.ValidationSteps[0].Status.ShouldBe("Valid");
        res.ValidationSteps[1].Status.ShouldBe("Invalid");
        res.ValidationSteps[1].ErrorMessage.ShouldBe("Buyer TIN C999 does not exist");
        handler.LastRequestUri.ShouldContain("/api/v1.0/documents/UUID-DET-1/details");
    }

    [Fact]
    public async Task LhdnApiClient_GetNotificationsAsync_BuildsQueryAndParsesNotifications()
    {
        var body = """
        {
          "metadata": { "hasNext": true },
          "result": [
            {
              "notificationId": "NOTIF-001",
              "receiverName": "Acme Sdn Bhd",
              "notificationDeliveryId": "DEL-001",
              "creationDateTime": "2026-03-01T10:00:00Z",
              "deliveredDateTime": "2026-03-01T10:01:00Z",
              "notificationSubject": "Document Validated",
              "typeId": 3,
              "typeName": "Document Validated",
              "finalMessage": "Invoice SI-001 validated",
              "address": "tax@acme.my",
              "language": "en",
              "status": "delivered"
            }
          ]
        }
        """;
        var handler = new StubHttpMessageHandler(System.Net.HttpStatusCode.OK, body);
        var factory = Substitute.For<System.Net.Http.IHttpClientFactory>();
        factory.CreateClient("LhdnApi").Returns(new System.Net.Http.HttpClient(handler));
        var client = new LhdnApiClient(factory, Substitute.For<Microsoft.Extensions.Logging.ILogger<LhdnApiClient>>());

        var res = await client.GetNotificationsAsync("tok", new LhdnNotificationsRequest
        {
            Type = "3",
            Status = "delivered",
            DateFrom = new System.DateTime(2026, 3, 1, 0, 0, 0, System.DateTimeKind.Utc),
            PageNo = 1,
            PageSize = 50,
        }, LhdnEnvironment.Sandbox);

        res.IsSuccess.ShouldBeTrue();
        res.HasNext.ShouldBeTrue();
        res.Notifications.Count.ShouldBe(1);
        res.Notifications[0].NotificationId.ShouldBe("NOTIF-001");
        res.Notifications[0].TypeId.ShouldBe("3");
        res.Notifications[0].TypeName.ShouldBe("Document Validated");
        res.Notifications[0].Status.ShouldBe("delivered");
        handler.LastRequestUri.ShouldContain("/api/v1.0/notifications/get?");
        handler.LastRequestUri.ShouldContain("type=3");
        handler.LastRequestUri.ShouldContain("status=delivered");
        handler.LastRequestUri.ShouldContain("dateFrom=2026-03-01");
    }

    private sealed class StubHttpMessageHandler : System.Net.Http.HttpMessageHandler
    {
        private readonly System.Net.HttpStatusCode _status;
        private readonly string _body;
        public string LastRequestUri { get; private set; } = string.Empty;
        public string LastRequestBody { get; private set; } = string.Empty;
        public StubHttpMessageHandler(System.Net.HttpStatusCode status, string body) { _status = status; _body = body; }
        protected override async Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, System.Threading.CancellationToken cancellationToken)
        {
            LastRequestUri = request.RequestUri?.ToString() ?? string.Empty;
            LastRequestBody = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;
            return new System.Net.Http.HttpResponseMessage(_status)
            {
                Content = new System.Net.Http.StringContent(_body, System.Text.Encoding.UTF8, "application/json")
            };
        }
    }
}
