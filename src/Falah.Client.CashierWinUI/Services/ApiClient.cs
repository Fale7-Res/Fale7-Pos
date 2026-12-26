using System.Net.Http;
using System.Net.Http.Json;
using Falah.Application.Approvals;
using Falah.Application.CashDrawer;
using Falah.Application.Delivery;
using Falah.Application.Expenses;
using Falah.Application.Menu;
using Falah.Application.Orders;
using Falah.Application.Printing;
using Falah.Application.Shifts;
using Falah.Application.Treasury;
using Falah.Application.Users;

namespace Falah.Client.CashierWinUI.Services;

/// <summary>
/// The ONLY way this WinUI client ever talks to the restaurant's data - every call goes to
/// Falah.Server over HTTP. There is no SQL Server connection string anywhere in this project, and
/// there must never be one: the server remains the sole financial authority (prices, totals,
/// idempotency, OrderNumber, inventory) even when this client happens to run on the same physical
/// machine as the Host.
/// </summary>
public sealed partial class ApiClient
{
    private readonly HttpClient _http;

    /// <summary>Report exports only: a month's PDF can take longer than the 10 s every till request is held to. Same
    /// server address, and each request carries the session token explicitly (ApiClient.Controls.Export).</summary>
    private readonly HttpClient _exportHttp;

    public ApiClient(HttpClient http) { _http = http; _exportHttp = http; }

    public ApiClient(string baseAddress = "http://localhost:5151")
    {
        // Runtime logging audit 2026-11-23: every call carries a correlation id and failures are written
        // to the station log (CorrelationLoggingHandler).
        _http = new HttpClient(new Falah.Client.Diagnostics.CorrelationLoggingHandler(new HttpClientHandler()))
        { BaseAddress = Falah.Application.Security.ServerEndpointPolicy.RequireSecureAddress(baseAddress), Timeout = TimeSpan.FromSeconds(10) };
        _exportHttp = new HttpClient(new Falah.Client.Diagnostics.CorrelationLoggingHandler(new HttpClientHandler()))
        { BaseAddress = _http.BaseAddress, Timeout = TimeSpan.FromMinutes(3) };
    }

    /// <summary>Where product photos are fetched from. Images are the one thing this client loads
    /// by URL rather than through a typed call, because an Image control does its own download -
    /// so it needs the address, not the bytes.</summary>
    public Uri? ProductImageUri(string productId, string? version) =>
        string.IsNullOrEmpty(version) || _http.BaseAddress is null
            ? null
            // The version rides in the query string purely so a replaced photo is a different URL;
            // the server ignores it and serves whatever the current image is.
            : new Uri(_http.BaseAddress, $"/api/products/{Uri.EscapeDataString(productId)}/image?v={Uri.EscapeDataString(version)}");

    public async Task<bool> PingHealthAsync(CancellationToken ct = default)
    {
        try
        {
            using var response = await _http.GetAsync("/health", ct);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public sealed record ApiResult<T>(bool Success, T? Value, string? Error, bool OutcomeUnknown = false, int StatusCode = 0);

    private static async Task<ApiResult<T>> ReadResultAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            var value = await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct);
            return value is null ? new(false, default, "لم يصل تأكيد صالح للعملية. أعد المحاولة للتحقق.", true)
                : new ApiResult<T>(true, value, null, false, (int)response.StatusCode);
        }

        string? message = null;
        bool? retryable = null;
        try
        {
            var body = await response.Content.ReadFromJsonAsync<ErrorBody>(cancellationToken: ct);
            message = body?.error;
            retryable = body?.retryable;
            // QA-01 (audit 2026-11-23): the server's message asks the employee to quote the reference -
            // so it is shown. It is the same value the server logged and this station's log line carries.
            if (message is not null && !string.IsNullOrWhiteSpace(body?.reference))
                message = $"{message} (الرقم المرجعي: {body!.reference})";
        }
        catch
        {
            // Body wasn't the expected {error} shape - fall through to the generic message below.
        }
        message ??= response.StatusCode switch
        {
            System.Net.HttpStatusCode.Unauthorized => "رمز الدخول غير صحيح.",
            System.Net.HttpStatusCode.NotFound => "العنصر المطلوب غير موجود.",
            _ => $"حدث خطأ غير متوقع من السيرفر ({(int)response.StatusCode}).",
        };
        return new ApiResult<T>(false, default, message, (int)response.StatusCode >= 500 && retryable != false, (int)response.StatusCode);
    }

    /// <summary>
    /// A GET that failed in transport. Unlike a command, a read changes nothing, so there is no
    /// outcome to verify: saying "retry with the same data to check the operation" on a screen the
    /// operator only opened to LOOK at something reads as though their money may have moved. The
    /// honest message is that the screen could not be loaded, and the cure is simply to try again.
    /// </summary>
    private static async Task<ApiResult<T>> ReadAsync<T>(Func<Task<HttpResponseMessage>> send, CancellationToken ct)
    {
        try
        {
            using var response = await send();
            return await ReadResultAsync<T>(response, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or System.IO.IOException)
        {
            Falah.Client.Diagnostics.ClientLog.AnswerFailed(ex);
            return new(false, default, "تعذر تحميل البيانات من السيرفر. تأكد من الاتصال ثم أعد المحاولة.", true);
        }
    }

    /// <summary>
    /// A command that failed in transport. The request may or may not have reached the server and
    /// been applied, so the message deliberately tells the operator to retry with the SAME data:
    /// every command carries an idempotency key, so a repeat either completes the original or
    /// returns its result, and never performs it twice. Do not soften this wording - see ReadAsync
    /// for the read-only case.
    /// </summary>
    private static async Task<ApiResult<T>> SendAsync<T>(Func<Task<HttpResponseMessage>> send, CancellationToken ct)
    {
        try
        {
            using var response = await send();
            return await ReadResultAsync<T>(response, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or System.IO.IOException)
        {
            Falah.Client.Diagnostics.ClientLog.AnswerFailed(ex);
            return new(false, default, "تعذر التحقق من نتيجة الاتصال. أعد المحاولة بنفس البيانات للتحقق من العملية.", true);
        }
    }

    private static async Task<ApiResult<bool>> SendEmptyAsync(Func<Task<HttpResponseMessage>> send, CancellationToken ct)
    {
        try
        {
            using var response = await send();
            return response.IsSuccessStatusCode ? new(true, true, null, StatusCode: (int)response.StatusCode)
                : await ReadResultAsync<bool>(response, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or System.IO.IOException)
        {
            Falah.Client.Diagnostics.ClientLog.AnswerFailed(ex);
            return new(false, false, "تعذر التحقق من نتيجة الاتصال. أعد المحاولة بنفس البيانات للتحقق من العملية.", true);
        }
    }

    public Task<ApiResult<CurrentShiftDto>> GetCurrentShiftAsync(CancellationToken ct = default) =>
        ReadAsync<CurrentShiftDto>(() => _http.GetAsync("/api/shifts/current", ct), ct);
    /// <summary>The float the last close left in the drawer (null amount on an empty drawer).</summary>
    public Task<ApiResult<DrawerFloatDto>> GetDrawerFloatAsync(CancellationToken ct = default) =>
        ReadAsync<DrawerFloatDto>(() => _http.GetAsync("/api/shifts/drawer-float", ct), ct);
    /// <summary>Who may receive a close's handed-over cash.</summary>
    public Task<ApiResult<IReadOnlyList<HandoverReceiverDto>>> GetHandoverReceiversAsync(CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<HandoverReceiverDto>>(() => _http.GetAsync("/api/shifts/handover-receivers", ct), ct);
    public Task<ApiResult<IReadOnlyList<Falah.Application.Pricing.TaxRuleDto>>> GetTaxRulesAsync(CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<Falah.Application.Pricing.TaxRuleDto>>(() => _http.GetAsync("/api/tax-rules", ct), ct);
    public Task<ApiResult<Falah.Application.Settings.SettingsDto>> GetSettingsAsync(CancellationToken ct = default) =>
        ReadAsync<Falah.Application.Settings.SettingsDto>(() => _http.GetAsync("/api/settings", ct), ct);
    public Task<ApiResult<Falah.Application.Customers.CustomerDto>> LookupCustomerAsync(string phone, CancellationToken ct = default) =>
        ReadAsync<Falah.Application.Customers.CustomerDto>(() => _http.GetAsync($"/api/customers/lookup?phone={Uri.EscapeDataString(phone)}", ct), ct);
    /// <summary>Owner, 2026-12-25 (the customer bar): phone digits, a name or a street; one row per saved address.</summary>
    public Task<ApiResult<IReadOnlyList<Falah.Application.Customers.CustomerSearchRowDto>>> SearchCustomersAsync(string q, CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<Falah.Application.Customers.CustomerSearchRowDto>>(() => _http.GetAsync($"/api/customers/search?q={Uri.EscapeDataString(q)}", ct), ct);
    /// <summary>CUS-0002: owner only; the server hides the customer from staff and keeps the record.</summary>
    public Task<ApiResult<bool>> HideCustomerAsync(Falah.Application.Customers.HideCustomerRequest request, CancellationToken ct = default) =>
        SendEmptyAsync(() => _http.PostAsJsonAsync($"/api/customers/{Uri.EscapeDataString(request.CustomerId)}/hide", request, ct), ct);
    public Task<ApiResult<Falah.Application.Customers.CustomerDto>> SaveCustomerAsync(Falah.Application.Customers.UpsertCustomerRequest request, CancellationToken ct = default) =>
        SendAsync<Falah.Application.Customers.CustomerDto>(() => _http.PostAsJsonAsync("/api/customers/upsert", request, ct), ct);
    /// <summary>Owner, 2026-12-21: correct or remove one saved address. Both are safe to repeat after a lost answer.</summary>
    public Task<ApiResult<Falah.Application.Customers.CustomerDto>> UpdateCustomerAddressAsync(string customerId, string addressId, Falah.Application.Customers.UpdateCustomerAddressRequest request, CancellationToken ct = default) =>
        SendAsync<Falah.Application.Customers.CustomerDto>(() => _http.PutAsJsonAsync(CustomerAddressUrl(customerId, addressId), request, ct), ct);
    public Task<ApiResult<Falah.Application.Customers.CustomerDto>> DeleteCustomerAddressAsync(string customerId, string addressId, CancellationToken ct = default) =>
        SendAsync<Falah.Application.Customers.CustomerDto>(() => _http.DeleteAsync(CustomerAddressUrl(customerId, addressId), ct), ct);
    /// <summary>Owner, 2026-12-22: the streets and services saved so far, for the one-tap address suggestions.</summary>
    public Task<ApiResult<IReadOnlyList<Falah.Application.Customers.AddressHintDto>>> GetAddressHintsAsync(CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<Falah.Application.Customers.AddressHintDto>>(() => _http.GetAsync("/api/customers/address-hints", ct), ct);
    /// <summary>Owner only: customers' saved addresses that look like one place, and merging them into the one kept.</summary>
    public Task<ApiResult<IReadOnlyList<Falah.Application.Customers.DuplicateAddressGroupDto>>> GetDuplicateAddressesAsync(CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<Falah.Application.Customers.DuplicateAddressGroupDto>>(() => _http.GetAsync("/api/customers/duplicate-addresses", ct), ct);
    public Task<ApiResult<Falah.Application.Customers.CustomerDto>> MergeCustomerAddressesAsync(string customerId, Falah.Application.Customers.MergeCustomerAddressesRequest request, CancellationToken ct = default) =>
        SendAsync<Falah.Application.Customers.CustomerDto>(() => _http.PostAsJsonAsync($"/api/customers/{Uri.EscapeDataString(customerId)}/addresses/merge", request, ct), ct);
    private static string CustomerAddressUrl(string customerId, string addressId) =>
        $"/api/customers/{Uri.EscapeDataString(customerId)}/addresses/{Uri.EscapeDataString(addressId)}";

    private sealed record ErrorBody(string? error, bool? retryable = null, string? reference = null);

    /// <summary>The session token this client presents on every later request. Set once at login
    /// and cleared at logout; without it the server refuses everything, which is the point - the
    /// acting user is now something the server establishes rather than something we assert.</summary>
    private string? _sessionToken;

    /// <summary>Owner, 2026-11-24: the last login's PIN was past its age; the login screen asks for a new one.</summary>
    public bool LastLoginRequiresPinChange { get; private set; }

    public async Task<ApiResult<UserSummaryDto>> LoginByPinAsync(string pin, CancellationToken ct = default)
    {
        LastLoginRequiresPinChange = false;
        var result = await SendAsync<LoginResultDto>(
            () => _http.PostAsJsonAsync("/api/auth/login-by-pin", new LoginByPinRequest(pin), ct), ct);
        if (!result.Success || result.Value is null)
            return new ApiResult<UserSummaryDto>(false, null, result.Error, result.OutcomeUnknown, result.StatusCode);

        _sessionToken = result.Value.Token;
        _http.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _sessionToken);
        LastLoginRequiresPinChange = result.Value.PinChangeRequired;

        return new ApiResult<UserSummaryDto>(true,
            new UserSummaryDto(result.Value.Id, result.Value.Name, result.Value.Role, result.Value.Permissions),
            null, false, result.StatusCode);
    }

    /// <summary>Ends the session server-side. Locking the screen without this would leave a working
    /// token behind, which is exactly the state a shared till should not be left in.</summary>
    public async Task LogoutAsync(CancellationToken ct = default)
    {
        if (_sessionToken is null) return;
        try { await _http.PostAsync("/api/auth/logout", content: null, ct); }
        catch { /* the local session ends either way; a stranded token expires on its own. */ }
        _sessionToken = null;
        _http.DefaultRequestHeaders.Authorization = null;
    }

    public async Task<ApiResult<MenuResponse>> GetMenuAsync(CancellationToken ct = default)
    {
        return await ReadAsync<MenuResponse>(() => _http.GetAsync("/api/menu", ct), ct);
    }

    public async Task<ApiResult<OpenShiftResult>> OpenShiftAsync(OpenShiftRequest request, CancellationToken ct = default)
    {
        return await SendAsync<OpenShiftResult>(() => _http.PostAsJsonAsync("/api/shifts/open", request, ct), ct);
    }

    public async Task<ApiResult<PrepareShiftCloseResult>> PrepareShiftCloseAsync(PrepareShiftCloseRequest request, CancellationToken ct = default)
    {
        return await SendAsync<PrepareShiftCloseResult>(() => _http.PostAsJsonAsync("/api/shifts/prepare-close", request, ct), ct);
    }

    public async Task<ApiResult<CloseShiftResult>> CloseShiftAsync(CloseShiftRequest request, CancellationToken ct = default)
    {
        return await SendAsync<CloseShiftResult>(() => _http.PostAsJsonAsync("/api/shifts/close", request, ct), ct);
    }

    public async Task<ApiResult<CheckoutOrderResult>> CheckoutAsync(CheckoutOrderRequest request, CancellationToken ct = default)
    {
        return await SendAsync<CheckoutOrderResult>(() => _http.PostAsJsonAsync("/api/orders/checkout", request, ct), ct);
    }

    /// <summary>UI-0025: the customer pays for an awaiting pickup at collection.</summary>
    public Task<ApiResult<CheckoutOrderResult>> CollectPickupAsync(CollectPickupPaymentRequest request, CancellationToken ct = default) =>
        SendAsync<CheckoutOrderResult>(() => _http.PostAsJsonAsync("/api/orders/collect-pickup", request, ct), ct);

    /// <summary>UI-0025: a manager cancels a pickup whose customer never came (nothing to refund).</summary>
    /// <summary>Workflow redesign (owner, 2026-11-24): the live delivery and pickup queue, stages computed by the server.</summary>
    public Task<ApiResult<List<QueueOrderDto>>> GetOrderQueueAsync(CancellationToken ct = default) =>
        SendAsync<List<QueueOrderDto>>(() => _http.GetAsync("/api/orders/queue", ct), ct);
    /// <summary>Owner, 2026-11-25 («ترحيل»): finished orders leave the queue's screen; nothing is deleted.</summary>
    public Task<ApiResult<ClearOrderQueueResult>> ClearOrderQueueAsync(ClearOrderQueueRequest request, CancellationToken ct = default) =>
        SendAsync<ClearOrderQueueResult>(() => _http.PostAsJsonAsync("/api/orders/queue/clear", request, ct), ct);

    public Task<ApiResult<bool>> SendKitchenInvoiceAsync(SendKitchenInvoiceRequest request, CancellationToken ct = default) =>
        SendEmptyAsync(() => _http.PostAsJsonAsync($"/api/orders/{Uri.EscapeDataString(request.OrderId)}/kitchen-invoice", request, ct), ct);

    public Task<ApiResult<HandOverPickupResult>> HandOverPickupAsync(HandOverPickupRequest request, CancellationToken ct = default) =>
        SendAsync<HandOverPickupResult>(() => _http.PostAsJsonAsync("/api/orders/hand-over-pickup", request, ct), ct);

    public Task<ApiResult<bool>> CancelUncollectedPickupAsync(CancelUncollectedPickupRequest request, CancellationToken ct = default) =>
        SendEmptyAsync(() => _http.PostAsJsonAsync("/api/orders/cancel-uncollected-pickup", request, ct), ct);

    /// <summary>UI-0025: the pickups waiting at the counter to be paid and collected.</summary>
    /// <summary>Audit 2026-11-25 U19: InstaPay/wallet transfers still waiting for their confirmation.</summary>
    public Task<ApiResult<List<PendingTransferDto>>> GetPendingTransfersAsync(CancellationToken ct = default) =>
        ReadAsync<List<PendingTransferDto>>(() => _http.GetAsync("/api/orders/pending-transfers", ct), ct);

    public Task<ApiResult<List<AwaitingPickupDto>>> GetAwaitingPickupsAsync(CancellationToken ct = default) =>
        ReadAsync<List<AwaitingPickupDto>>(() => _http.GetAsync("/api/orders/awaiting-collection", ct), ct);

    public async Task<ApiResult<RefundOrderResult>> RefundAsync(RefundOrderRequest request, CancellationToken ct = default)
    {
        return await SendAsync<RefundOrderResult>(() => _http.PostAsJsonAsync("/api/orders/refund", request, ct), ct);
    }

    public async Task<ApiResult<ConfirmElectronicPaymentResult>> ConfirmElectronicPaymentAsync(ConfirmElectronicPaymentRequest request, CancellationToken ct = default)
    {
        return await SendAsync<ConfirmElectronicPaymentResult>(() => _http.PostAsJsonAsync("/api/orders/confirm-electronic-payment", request, ct), ct);
    }

    public async Task<ApiResult<CancelPendingElectronicPaymentResult>> CancelPendingElectronicPaymentAsync(CancelPendingElectronicPaymentRequest request, CancellationToken ct = default)
    {
        return await SendAsync<CancelPendingElectronicPaymentResult>(() => _http.PostAsJsonAsync("/api/orders/cancel-pending-electronic-payment", request, ct), ct);
    }

    public async Task<ApiResult<IReadOnlyList<DeliveryServiceDto>>> GetActiveDeliveryServicesAsync(CancellationToken ct = default)
    {
        return await ReadAsync<IReadOnlyList<DeliveryServiceDto>>(() => _http.GetAsync("/api/delivery/services", ct), ct);
    }

    /// <summary>Scope is decided server-side: without orders_view_all the caller gets only the
    /// currently-open shift's orders.</summary>
    /// <summary>Audit 2026-11-23, F-06: a Cairo date range and a row cap - the whole history in one call stopped
    /// fitting in the call's timeout as the restaurant's history grew.</summary>
    public Task<ApiResult<IReadOnlyList<OrderDetailsDto>>> GetOrdersAsync(string actorUserId, DateOnly? from = null, DateOnly? to = null,
        int? limit = null, CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<OrderDetailsDto>>(() => _http.GetAsync(
            $"/api/orders?actorUserId={Uri.EscapeDataString(actorUserId)}"
            + (from is { } f ? $"&from={f:yyyy-MM-dd}" : "") + (to is { } t ? $"&to={t:yyyy-MM-dd}" : "")
            + (limit is { } l ? $"&limit={l}" : ""), ct), ct);

    // ---------------- Menu / tax / pricing ----------------

    public Task<ApiResult<IReadOnlyList<Falah.Application.Pricing.PriceRuleDto>>> GetPriceRulesAsync(CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<Falah.Application.Pricing.PriceRuleDto>>(() => _http.GetAsync("/api/price-rules", ct), ct);

    public Task<ApiResult<bool>> SetProductAvailabilityAsync(Falah.Application.Menu.SetProductAvailabilityRequest request, CancellationToken ct = default) =>
        SendEmptyAsync(() => _http.PostAsJsonAsync(
            $"/api/products/{Uri.EscapeDataString(request.ProductId)}/availability", request, ct), ct);

    // ---------------- Settings / backup / control centre / printing ----------------

    public Task<ApiResult<Falah.Application.Settings.SettingsDto>> UpdateSettingsAsync(Falah.Application.Settings.UpdateSettingsRequest request, CancellationToken ct = default) =>
        SendAsync<Falah.Application.Settings.SettingsDto>(() => _http.PutAsJsonAsync("/api/settings", request, ct), ct);

    public Task<ApiResult<IReadOnlyList<Falah.Application.Backup.BackupRecordDto>>> GetBackupsAsync(CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<Falah.Application.Backup.BackupRecordDto>>(() => _http.GetAsync("/api/backups", ct), ct);

    public Task<ApiResult<Falah.Application.Backup.BackupRecordDto>> CreateBackupAsync(Falah.Application.Backup.CreateBackupRequest request, CancellationToken ct = default) =>
        SendAsync<Falah.Application.Backup.BackupRecordDto>(() => _http.PostAsJsonAsync("/api/backups", request, ct), ct);

    public Task<ApiResult<Falah.Application.Backup.BackupRecordDto>> VerifyBackupAsync(Falah.Application.Backup.VerifyBackupRequest request, CancellationToken ct = default) =>
        SendAsync<Falah.Application.Backup.BackupRecordDto>(() => _http.PostAsJsonAsync(
            $"/api/backups/{Uri.EscapeDataString(request.BackupRecordId)}/verify", request, ct), ct);

    /// <summary>The day currently in play, or a 404 that the caller must treat as the legitimate
    /// "no day open" state rather than an error.</summary>
    public Task<ApiResult<Falah.Application.BusinessDay.BusinessDayDto>> GetCurrentBusinessDayAsync(CancellationToken ct = default) =>
        ReadAsync<Falah.Application.BusinessDay.BusinessDayDto>(() => _http.GetAsync("/api/business-day/current", ct), ct);

    public Task<ApiResult<Falah.Application.BusinessDay.BusinessDayDto>> GetBusinessDayAsync(string id, CancellationToken ct = default) =>
        ReadAsync<Falah.Application.BusinessDay.BusinessDayDto>(() => _http.GetAsync($"/api/business-day/{Uri.EscapeDataString(id)}", ct), ct);

    public Task<ApiResult<IReadOnlyList<Falah.Application.BusinessDay.CloseBlockerDto>>> GetCloseBlockersAsync(string id, CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<Falah.Application.BusinessDay.CloseBlockerDto>>(() => _http.GetAsync(
            $"/api/business-day/{Uri.EscapeDataString(id)}/close-blockers", ct), ct);

    public Task<ApiResult<IReadOnlyList<Falah.Application.BusinessDay.ChecklistItemStatusDto>>> GetChecklistAsync(string id, CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<Falah.Application.BusinessDay.ChecklistItemStatusDto>>(() => _http.GetAsync(
            $"/api/business-day/{Uri.EscapeDataString(id)}/checklist", ct), ct);

    public Task<ApiResult<bool>> CompleteChecklistItemAsync(Falah.Application.BusinessDay.CompleteChecklistItemRequest request, CancellationToken ct = default) =>
        SendEmptyAsync(() => _http.PostAsJsonAsync(
            $"/api/business-day/{Uri.EscapeDataString(request.BusinessDayId)}/checklist/{Uri.EscapeDataString(request.ItemId)}", request, ct), ct);

    public Task<ApiResult<IReadOnlyList<Falah.Application.BusinessDay.ControlExceptionDto>>> GetExceptionsAsync(string id, CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<Falah.Application.BusinessDay.ControlExceptionDto>>(() => _http.GetAsync(
            $"/api/business-day/{Uri.EscapeDataString(id)}/exceptions", ct), ct);

    public Task<ApiResult<IReadOnlyList<Falah.Application.BusinessDay.BusinessDayDto>>> GetBusinessDaysAsync(CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<Falah.Application.BusinessDay.BusinessDayDto>>(() => _http.GetAsync("/api/business-days", ct), ct);

    public Task<ApiResult<Falah.Application.BusinessDay.OpenBusinessDayResult>> OpenBusinessDayAsync(Falah.Application.BusinessDay.OpenBusinessDayRequest request, CancellationToken ct = default) =>
        SendAsync<Falah.Application.BusinessDay.OpenBusinessDayResult>(() => _http.PostAsJsonAsync("/api/business-day/open", request, ct), ct);

    public Task<ApiResult<Falah.Application.BusinessDay.BusinessDayCloseSnapshotDto>> CloseBusinessDayAsync(Falah.Application.BusinessDay.CloseBusinessDayRequest request, CancellationToken ct = default) =>
        SendAsync<Falah.Application.BusinessDay.BusinessDayCloseSnapshotDto>(() => _http.PostAsJsonAsync(
            $"/api/business-day/{Uri.EscapeDataString(request.BusinessDayId)}/close", request, ct), ct);

    public Task<ApiResult<Falah.Application.BusinessDay.BusinessDayDto>> ReopenBusinessDayAsync(Falah.Application.BusinessDay.ReopenBusinessDayRequest request, CancellationToken ct = default) =>
        SendAsync<Falah.Application.BusinessDay.BusinessDayDto>(() => _http.PostAsJsonAsync(
            $"/api/business-day/{Uri.EscapeDataString(request.BusinessDayId)}/reopen", request, ct), ct);

    public Task<ApiResult<bool>> SetExceptionStatusAsync(Falah.Application.BusinessDay.SetExceptionStatusRequest request, CancellationToken ct = default) =>
        SendEmptyAsync(() => _http.PostAsJsonAsync(
            $"/api/control-exceptions/{Uri.EscapeDataString(request.ExceptionId)}/status", request, ct), ct);

    public Task<ApiResult<Falah.Application.Reports.BusinessDayReconciliationDto>> GetBusinessDayReconciliationAsync(string businessDayId, string actorUserId, CancellationToken ct = default) =>
        ReadAsync<Falah.Application.Reports.BusinessDayReconciliationDto>(() => _http.GetAsync(
            $"/api/reports/business-day/{Uri.EscapeDataString(businessDayId)}?actorUserId={Uri.EscapeDataString(actorUserId)}", ct), ct);

    public Task<ApiResult<Falah.Application.Reports.DailySummaryDto>> GetDailySummaryAsync(string businessDayId, string actorUserId, CancellationToken ct = default) =>
        ReadAsync<Falah.Application.Reports.DailySummaryDto>(() => _http.GetAsync(
            $"/api/reports/daily-summary/{Uri.EscapeDataString(businessDayId)}?actorUserId={Uri.EscapeDataString(actorUserId)}", ct), ct);

    /// <summary>"كشف اليوم" - one Cairo business date at a time (never a range - see the server
    /// endpoint's own doc comment). businessDate null asks the server for today's own Cairo date.</summary>
    public Task<ApiResult<Falah.Application.Reports.DailyStatementDto>> GetDailyStatementAsync(
        string actorUserId, DateOnly? businessDate = null, CancellationToken ct = default) =>
        ReadAsync<Falah.Application.Reports.DailyStatementDto>(() => _http.GetAsync(
            $"/api/reports/daily-statement?actorUserId={Uri.EscapeDataString(actorUserId)}" +
            (businessDate is { } d ? $"&businessDate={d:yyyy-MM-dd}" : ""), ct), ct);

    public Task<ApiResult<Falah.Application.BusinessDay.BusinessDayCloseSnapshotDto>> GetLatestCloseSnapshotAsync(string businessDayId, CancellationToken ct = default) =>
        ReadAsync<Falah.Application.BusinessDay.BusinessDayCloseSnapshotDto>(() => _http.GetAsync(
            $"/api/business-day/{Uri.EscapeDataString(businessDayId)}/close-snapshot", ct), ct);

    public Task<ApiResult<IReadOnlyList<Falah.Application.BusinessDay.BusinessDayCloseSnapshotDto>>> GetCloseSnapshotsAsync(string businessDayId, CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<Falah.Application.BusinessDay.BusinessDayCloseSnapshotDto>>(() => _http.GetAsync(
            $"/api/business-day/{Uri.EscapeDataString(businessDayId)}/close-snapshots", ct), ct);

    public Task<ApiResult<PrintingOverviewDto>> GetPrintingOverviewAsync(CancellationToken ct = default) =>
        ReadAsync<PrintingOverviewDto>(() => _http.GetAsync("/api/print-jobs/overview", ct), ct);

    public Task<ApiResult<IReadOnlyList<PrintJobDto>>> GetPendingPrintJobsAsync(string route, CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<PrintJobDto>>(() => _http.GetAsync(
            $"/api/print-jobs/pending?route={Uri.EscapeDataString(route)}", ct), ct);

    // ---------------- Users / permissions / audit ----------------

    public Task<ApiResult<CreateUserResult>> CreateUserAsync(CreateUserRequest request, CancellationToken ct = default) =>
        SendAsync<CreateUserResult>(() => _http.PostAsJsonAsync("/api/users", request, ct), ct);

    public Task<ApiResult<bool>> ChangePinAsync(ChangePinRequest request, CancellationToken ct = default) =>
        SendEmptyAsync(() => _http.PostAsJsonAsync(
            $"/api/users/{Uri.EscapeDataString(request.UserId)}/change-pin", request, ct), ct);

    public Task<ApiResult<IReadOnlyList<UserDetailsDto>>> GetAllUsersAsync(string actorUserId, CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<UserDetailsDto>>(() => _http.GetAsync(
            $"/api/users/all?actorUserId={Uri.EscapeDataString(actorUserId)}", ct), ct);

    public Task<ApiResult<IReadOnlyList<Falah.Domain.Authorization.PermissionDefinition>>> GetPermissionCatalogAsync(CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<Falah.Domain.Authorization.PermissionDefinition>>(() => _http.GetAsync("/api/permissions/catalog", ct), ct);

    public Task<ApiResult<bool>> SetUserActiveAsync(SetUserActiveRequest request, CancellationToken ct = default) =>
        SendEmptyAsync(() => _http.PostAsJsonAsync(
            $"/api/users/{Uri.EscapeDataString(request.UserId)}/active", request, ct), ct);

    public Task<ApiResult<bool>> UpdateUserPermissionsAsync(UpdateUserPermissionsRequest request, CancellationToken ct = default) =>
        SendEmptyAsync(() => _http.PostAsJsonAsync(
            $"/api/users/{Uri.EscapeDataString(request.UserId)}/permissions", request, ct), ct);

    public Task<ApiResult<IReadOnlyList<Falah.Application.Audit.AuditEventDto>>> GetAuditEventsAsync(
        string actorUserId, string? category = null, string? severity = null, int limit = 200, CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<Falah.Application.Audit.AuditEventDto>>(() => _http.GetAsync(
            $"/api/audit/events?actorUserId={Uri.EscapeDataString(actorUserId)}&category={Uri.EscapeDataString(category ?? "")}&severity={Uri.EscapeDataString(severity ?? "")}&limit={limit}", ct), ct);

    // ---------------- Employees / attendance / payroll ----------------

    public Task<ApiResult<IReadOnlyList<Falah.Application.Employees.EmployeeDto>>> GetEmployeesAsync(CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<Falah.Application.Employees.EmployeeDto>>(() => _http.GetAsync("/api/employees", ct), ct);

    public sealed record EmployeeBalanceDto(string EmployeeId, long BalancePiastres);

    /// <summary>PERF-0006: every employee's balance in one request (an absent id means 0).</summary>
    public Task<ApiResult<Dictionary<string, long>>> GetEmployeeBalancesAsync(CancellationToken ct = default) =>
        ReadAsync<Dictionary<string, long>>(() => _http.GetAsync("/api/employees/balances", ct), ct);

    public Task<ApiResult<EmployeeBalanceDto>> GetEmployeeBalanceAsync(string employeeId, CancellationToken ct = default) =>
        ReadAsync<EmployeeBalanceDto>(() => _http.GetAsync($"/api/employees/{Uri.EscapeDataString(employeeId)}/balance", ct), ct);

    public Task<ApiResult<IReadOnlyList<Falah.Application.Employees.EmployeeLedgerEntryDto>>> GetEmployeeLedgerAsync(string employeeId, CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<Falah.Application.Employees.EmployeeLedgerEntryDto>>(() => _http.GetAsync(
            $"/api/employees/{Uri.EscapeDataString(employeeId)}/ledger", ct), ct);

    public Task<ApiResult<Falah.Application.Employees.EmployeeCashOutResult>> EmployeeCashOutAsync(Falah.Application.Employees.RecordEmployeeCashOutRequest request, CancellationToken ct = default) =>
        SendAsync<Falah.Application.Employees.EmployeeCashOutResult>(() => _http.PostAsJsonAsync(
            $"/api/employees/{Uri.EscapeDataString(request.EmployeeId)}/cash-out", request, ct), ct);

    /// <summary>Payroll/employee financial reporting over a Cairo business-date range. Gated on
    /// reports_view server-side, so the actor travels with the request like every other report.</summary>
    public Task<ApiResult<IReadOnlyList<Falah.Application.Employees.EmployeeFinancialReportLineDto>>> GetEmployeeFinancialReportAsync(
        string actorUserId, DateOnly from, DateOnly to, CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<Falah.Application.Employees.EmployeeFinancialReportLineDto>>(() => _http.GetAsync(
            $"/api/employees/financial-report?actorUserId={Uri.EscapeDataString(actorUserId)}" +
            $"&from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}", ct), ct);

    /// <summary>The standalone "PAY EMPLOYEE" flow - pays down the running balance from the
    /// restaurant's own accounts (Main/Bank/InstaPay), any time, any amount up to the balance. Never
    /// the same request as EmployeeCashOutAsync's "withdrawal" kind (drawer-sourced, shift-scoped).</summary>
    public Task<ApiResult<Falah.Application.Employees.PayEmployeeResult>> PayEmployeeAsync(Falah.Application.Employees.PayEmployeeRequest request, CancellationToken ct = default) =>
        SendAsync<Falah.Application.Employees.PayEmployeeResult>(() => _http.PostAsJsonAsync(
            $"/api/employees/{Uri.EscapeDataString(request.EmployeeId)}/pay", request, ct), ct);

    public Task<ApiResult<Falah.Application.Employees.EmployeeLedgerEntryDto>> RecordDailyWageAsync(Falah.Application.Employees.RecordDailyWageRequest request, CancellationToken ct = default) =>
        SendAsync<Falah.Application.Employees.EmployeeLedgerEntryDto>(() => _http.PostAsJsonAsync(
            $"/api/employees/{Uri.EscapeDataString(request.EmployeeId)}/daily-wage", request, ct), ct);

    public Task<ApiResult<Falah.Application.Employees.EmployeeLedgerEntryDto>> RecordOvertimeAsync(Falah.Application.Employees.RecordOvertimeRequest request, CancellationToken ct = default) =>
        SendAsync<Falah.Application.Employees.EmployeeLedgerEntryDto>(() => _http.PostAsJsonAsync(
            $"/api/employees/{Uri.EscapeDataString(request.EmployeeId)}/overtime", request, ct), ct);

    public Task<ApiResult<Falah.Application.Employees.EmployeeLedgerEntryDto>> RecordExtraShiftAsync(Falah.Application.Employees.RecordExtraShiftRequest request, CancellationToken ct = default) =>
        SendAsync<Falah.Application.Employees.EmployeeLedgerEntryDto>(() => _http.PostAsJsonAsync(
            $"/api/employees/{Uri.EscapeDataString(request.EmployeeId)}/extra-shift", request, ct), ct);

    public Task<ApiResult<IReadOnlyList<Falah.Application.Employees.AttendanceRecordDto>>> GetAttendanceAsync(DateOnly? date = null, string? employeeId = null, CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<Falah.Application.Employees.AttendanceRecordDto>>(() => _http.GetAsync(
            $"/api/attendance?employeeId={Uri.EscapeDataString(employeeId ?? "")}&date={(date is null ? "" : date.Value.ToString("yyyy-MM-dd"))}", ct), ct);

    public Task<ApiResult<Falah.Application.Employees.AttendanceRecordDto>> CorrectAttendanceAsync(Falah.Application.Employees.CorrectAttendanceRequest request, CancellationToken ct = default) =>
        SendAsync<Falah.Application.Employees.AttendanceRecordDto>(() => _http.PostAsJsonAsync(
            $"/api/attendance/{Uri.EscapeDataString(request.RecordId)}/correct", request, ct), ct);

    public Task<ApiResult<IReadOnlyList<Falah.Application.Employees.PayrollRunDto>>> GetPayrollRunsAsync(CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<Falah.Application.Employees.PayrollRunDto>>(() => _http.GetAsync("/api/payroll-runs", ct), ct);

    public Task<ApiResult<IReadOnlyList<Falah.Application.Employees.PayrollLineDto>>> GetPayrollLinesAsync(string runId, CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<Falah.Application.Employees.PayrollLineDto>>(() => _http.GetAsync(
            $"/api/payroll-runs/{Uri.EscapeDataString(runId)}/lines", ct), ct);

    public Task<ApiResult<Falah.Application.Employees.PayrollRunDto>> CreatePayrollRunAsync(Falah.Application.Employees.CreatePayrollRequest request, CancellationToken ct = default) =>
        SendAsync<Falah.Application.Employees.PayrollRunDto>(() => _http.PostAsJsonAsync("/api/payroll-runs", request, ct), ct);

    public Task<ApiResult<Falah.Application.Employees.PayrollRunDto>> TransitionPayrollAsync(Falah.Application.Employees.TransitionPayrollRequest request, CancellationToken ct = default) =>
        SendAsync<Falah.Application.Employees.PayrollRunDto>(() => _http.PostAsJsonAsync(
            $"/api/payroll-runs/{Uri.EscapeDataString(request.PayrollRunId)}/transition", request, ct), ct);

    public Task<ApiResult<Falah.Application.Employees.PayrollRunDto>> GetPayrollRunAsync(string runId, CancellationToken ct = default) =>
        ReadAsync<Falah.Application.Employees.PayrollRunDto>(() => _http.GetAsync(
            $"/api/payroll-runs/{Uri.EscapeDataString(runId)}", ct), ct);

    public Task<ApiResult<Falah.Application.Employees.PayPayrollResult>> PayPayrollAsync(Falah.Application.Employees.PayPayrollRequest request, CancellationToken ct = default) =>
        SendAsync<Falah.Application.Employees.PayPayrollResult>(() => _http.PostAsJsonAsync(
            $"/api/payroll-runs/{Uri.EscapeDataString(request.PayrollRunId)}/pay", request, ct), ct);

    // ---------------- Recipes / costing / loss ----------------

    public Task<ApiResult<IReadOnlyList<Falah.Application.Inventory.RecipeDto>>> GetRecipesAsync(CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<Falah.Application.Inventory.RecipeDto>>(() => _http.GetAsync("/api/recipes", ct), ct);

    public Task<ApiResult<Falah.Application.Inventory.RecipeCostDto>> GetRecipeCostAsync(string recipeId, string actorUserId, CancellationToken ct = default) =>
        ReadAsync<Falah.Application.Inventory.RecipeCostDto>(() => _http.GetAsync(
            $"/api/recipes/{Uri.EscapeDataString(recipeId)}/cost?actorUserId={Uri.EscapeDataString(actorUserId)}", ct), ct);

    public Task<ApiResult<Falah.Application.Inventory.MenuItemProfitabilityDto>> GetRecipeProfitabilityAsync(string recipeId, long sellingPricePiastres, string actorUserId, CancellationToken ct = default) =>
        ReadAsync<Falah.Application.Inventory.MenuItemProfitabilityDto>(() => _http.GetAsync(
            $"/api/recipes/{Uri.EscapeDataString(recipeId)}/profitability?sellingPricePiastres={sellingPricePiastres}&actorUserId={Uri.EscapeDataString(actorUserId)}", ct), ct);

    // The three below replaced a load that asked the server for a cost and then a margin for every
    // single recipe in turn - two hundred requests to draw one screen on this menu.

    public Task<ApiResult<IReadOnlyList<Falah.Application.Inventory.RecipeCostSummaryDto>>> GetRecipeCostSummariesAsync(string actorUserId, CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<Falah.Application.Inventory.RecipeCostSummaryDto>>(() => _http.GetAsync(
            $"/api/recipes/cost-summary?actorUserId={Uri.EscapeDataString(actorUserId)}", ct), ct);

    public Task<ApiResult<Falah.Application.Inventory.RecipeCostCoverageDto>> GetRecipeCostCoverageAsync(string actorUserId, CancellationToken ct = default) =>
        ReadAsync<Falah.Application.Inventory.RecipeCostCoverageDto>(() => _http.GetAsync(
            $"/api/recipes/cost-coverage?actorUserId={Uri.EscapeDataString(actorUserId)}", ct), ct);

    public Task<ApiResult<Falah.Application.Inventory.RecipeCostDetailDto>> GetRecipeCostDetailAsync(string recipeId, string actorUserId, CancellationToken ct = default) =>
        ReadAsync<Falah.Application.Inventory.RecipeCostDetailDto>(() => _http.GetAsync(
            $"/api/recipes/{Uri.EscapeDataString(recipeId)}/cost-detail?actorUserId={Uri.EscapeDataString(actorUserId)}", ct), ct);

    public Task<ApiResult<Falah.Application.Inventory.RecipeDto>> SaveRecipeAsync(Falah.Application.Inventory.SaveRecipeRequest request, CancellationToken ct = default) =>
        SendAsync<Falah.Application.Inventory.RecipeDto>(() => _http.PostAsJsonAsync("/api/recipes", request, ct), ct);

    public Task<ApiResult<Falah.Application.Inventory.LossSummaryDto>> GetLossSummaryAsync(string actorUserId, DateOnly businessDate, CancellationToken ct = default) =>
        ReadAsync<Falah.Application.Inventory.LossSummaryDto>(() => _http.GetAsync(
            $"/api/inventory/loss-summary?businessDate={businessDate:yyyy-MM-dd}&actorUserId={Uri.EscapeDataString(actorUserId)}", ct), ct);

    // ---------------- Purchasing / suppliers ----------------

    public Task<ApiResult<IReadOnlyList<Falah.Application.Purchasing.SupplierDto>>> GetSuppliersAsync(CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<Falah.Application.Purchasing.SupplierDto>>(() => _http.GetAsync("/api/suppliers", ct), ct);

    public Task<ApiResult<Falah.Application.Purchasing.AddSupplierResult>> AddSupplierAsync(Falah.Application.Purchasing.AddSupplierRequest request, CancellationToken ct = default) =>
        SendAsync<Falah.Application.Purchasing.AddSupplierResult>(() => _http.PostAsJsonAsync("/api/suppliers", request, ct), ct);

    public Task<ApiResult<IReadOnlyList<Falah.Application.Purchasing.SupplierLedgerEntryDto>>> GetSupplierLedgerAsync(string supplierId, CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<Falah.Application.Purchasing.SupplierLedgerEntryDto>>(() => _http.GetAsync(
            $"/api/suppliers/{Uri.EscapeDataString(supplierId)}/ledger", ct), ct);

    public Task<ApiResult<IReadOnlyList<Falah.Application.Purchasing.PurchaseDto>>> GetPurchasesAsync(CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<Falah.Application.Purchasing.PurchaseDto>>(() => _http.GetAsync("/api/purchases", ct), ct);

    public Task<ApiResult<Falah.Application.Purchasing.PurchaseDto>> ReceivePurchaseAsync(Falah.Application.Purchasing.ReceivePurchaseRequest request, CancellationToken ct = default) =>
        SendAsync<Falah.Application.Purchasing.PurchaseDto>(() => _http.PostAsJsonAsync("/api/purchases", request, ct), ct);

    public Task<ApiResult<Falah.Application.Purchasing.PurchaseDto>> PayPurchaseAsync(Falah.Application.Purchasing.PayPurchaseRequest request, CancellationToken ct = default) =>
        SendAsync<Falah.Application.Purchasing.PurchaseDto>(() => _http.PostAsJsonAsync(
            $"/api/purchases/{Uri.EscapeDataString(request.PurchaseId)}/payments", request, ct), ct);

    public Task<ApiResult<Falah.Application.Purchasing.PayablesAgingDto>> GetPayablesAgingAsync(CancellationToken ct = default) =>
        ReadAsync<Falah.Application.Purchasing.PayablesAgingDto>(() => _http.GetAsync("/api/purchases/payables-aging", ct), ct);

    public Task<ApiResult<Falah.Application.Purchasing.PurchaseDto>> SetPurchaseDueDateAsync(Falah.Application.Purchasing.SetPurchaseDueDateRequest request, CancellationToken ct = default) =>
        SendAsync<Falah.Application.Purchasing.PurchaseDto>(() => _http.PutAsJsonAsync(
            $"/api/purchases/{Uri.EscapeDataString(request.PurchaseId)}/due-date", request, ct), ct);

    // ---------------- Treasury (balances, ledger, owner-level money movement) ----------------

    public Task<ApiResult<TreasuryPositionDto>> GetTreasuryPositionAsync(string actorUserId, CancellationToken ct = default) =>
        ReadAsync<TreasuryPositionDto>(() => _http.GetAsync(
            $"/api/treasury/position?actorUserId={Uri.EscapeDataString(actorUserId)}", ct), ct);

    public Task<ApiResult<IReadOnlyList<TreasuryAccountBalanceDto>>> GetTreasuryBalancesAsync(string actorUserId, CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<TreasuryAccountBalanceDto>>(() => _http.GetAsync(
            $"/api/treasury/balances?actorUserId={Uri.EscapeDataString(actorUserId)}", ct), ct);

    public Task<ApiResult<IReadOnlyList<TreasuryMovementDto>>> GetTreasuryMovementsAsync(string actorUserId, string? accountId = null, int limit = 100, CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<TreasuryMovementDto>>(() => _http.GetAsync(
            $"/api/treasury/movements?actorUserId={Uri.EscapeDataString(actorUserId)}&accountId={Uri.EscapeDataString(accountId ?? "")}&limit={limit}", ct), ct);

    public Task<ApiResult<DepositResult>> TreasuryDepositAsync(DepositRequest request, CancellationToken ct = default) =>
        SendAsync<DepositResult>(() => _http.PostAsJsonAsync("/api/treasury/deposit", request, ct), ct);

    public Task<ApiResult<WithdrawalResult>> TreasuryWithdrawAsync(WithdrawalRequest request, CancellationToken ct = default) =>
        SendAsync<WithdrawalResult>(() => _http.PostAsJsonAsync("/api/treasury/withdraw", request, ct), ct);

    public Task<ApiResult<TransferResult>> TreasuryTransferAsync(TransferRequest request, CancellationToken ct = default) =>
        SendAsync<TransferResult>(() => _http.PostAsJsonAsync("/api/treasury/transfer", request, ct), ct);

    // ---------------- Inventory (items, balances, physical counts, waste, movement history) ----------------

    public Task<ApiResult<IReadOnlyList<Falah.Application.Inventory.InventoryItemDto>>> GetInventoryItemsAsync(CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<Falah.Application.Inventory.InventoryItemDto>>(() => _http.GetAsync("/api/inventory/items", ct), ct);

    public Task<ApiResult<Falah.Application.Inventory.CreateInventoryItemResult>> CreateInventoryItemAsync(Falah.Application.Inventory.CreateInventoryItemRequest request, CancellationToken ct = default) =>
        SendAsync<Falah.Application.Inventory.CreateInventoryItemResult>(() => _http.PostAsJsonAsync("/api/inventory/items", request, ct), ct);

    public Task<ApiResult<bool>> SetEstimatedCostAsync(Falah.Application.Inventory.SetEstimatedCostRequest request, CancellationToken ct = default) =>
        SendEmptyAsync(() => _http.PutAsJsonAsync($"/api/inventory/items/{Uri.EscapeDataString(request.InventoryItemId)}/estimated-cost", request, ct), ct);

    public Task<ApiResult<bool>> UpdateInventoryItemAsync(Falah.Application.Inventory.UpdateInventoryItemRequest request, CancellationToken ct = default) =>
        SendEmptyAsync(() => _http.PutAsJsonAsync($"/api/inventory/items/{Uri.EscapeDataString(request.Id)}", request, ct), ct);

    public Task<ApiResult<Falah.Application.Inventory.InventoryOverviewDto>> GetInventoryOverviewAsync(string actorUserId, CancellationToken ct = default) =>
        ReadAsync<Falah.Application.Inventory.InventoryOverviewDto>(() => _http.GetAsync(
            $"/api/inventory/overview?actorUserId={Uri.EscapeDataString(actorUserId)}", ct), ct);

    public Task<ApiResult<Falah.Application.Inventory.InventoryItemDetailDto>> GetInventoryItemDetailAsync(string inventoryItemId, string actorUserId, CancellationToken ct = default) =>
        ReadAsync<Falah.Application.Inventory.InventoryItemDetailDto>(() => _http.GetAsync(
            $"/api/inventory/items/{Uri.EscapeDataString(inventoryItemId)}/detail?actorUserId={Uri.EscapeDataString(actorUserId)}", ct), ct);

    public Task<ApiResult<Falah.Application.Inventory.RecordCountAdjustmentResult>> RecordCountAdjustmentAsync(Falah.Application.Inventory.RecordCountAdjustmentRequest request, CancellationToken ct = default) =>
        SendAsync<Falah.Application.Inventory.RecordCountAdjustmentResult>(() => _http.PostAsJsonAsync("/api/inventory/count-adjustments", request, ct), ct);

    public Task<ApiResult<Falah.Application.Inventory.RecordWasteResult>> RecordWasteAsync(Falah.Application.Inventory.RecordWasteRequest request, CancellationToken ct = default) =>
        SendAsync<Falah.Application.Inventory.RecordWasteResult>(() => _http.PostAsJsonAsync("/api/inventory/waste", request, ct), ct);

    public Task<ApiResult<IReadOnlyList<Falah.Application.Inventory.StockMovementDto>>> GetStockMovementsAsync(string? inventoryItemId = null, int limit = 50, CancellationToken ct = default, DateTimeOffset? from = null, DateTimeOffset? to = null, bool lossesOnly = false) =>
        ReadAsync<IReadOnlyList<Falah.Application.Inventory.StockMovementDto>>(() => _http.GetAsync(
            StockMovementsQuery(inventoryItemId, limit, from, to, lossesOnly), ct), ct);

    // Only parameters that have a value: an empty `from=`/`to=` cannot bind to DateTimeOffset? and the
    // server answered 400, so the Inventory screen never loaded its movements (native run 2026-11-07).
    private static string StockMovementsQuery(string? inventoryItemId, int limit, DateTimeOffset? from, DateTimeOffset? to, bool lossesOnly)
    {
        var query = $"/api/inventory/movements?limit={limit}&lossesOnly={lossesOnly.ToString().ToLowerInvariant()}";
        if (!string.IsNullOrEmpty(inventoryItemId)) query += $"&inventoryItemId={Uri.EscapeDataString(inventoryItemId)}";
        if (from is { } f) query += $"&from={Uri.EscapeDataString(f.ToString("O"))}";
        if (to is { } t) query += $"&to={Uri.EscapeDataString(t.ToString("O"))}";
        return query;
    }

    // ---------------- Reports (read-only; every endpoint is gated on reports_view server-side) ----------------

    /// <summary>DateOnly is serialized as the server's own route/query format (yyyy-MM-dd), never a
    /// culture-formatted date - an Arabic/Egyptian locale would otherwise send a string the model
    /// binder cannot parse.</summary>
    private static string Day(DateOnly? d) => d is null ? "" : d.Value.ToString("yyyy-MM-dd");

    // P0 fix: this used to always append "&shiftId=" - present-but-empty, not absent - so ASP.NET
    // Core bound the server's shiftId parameter to "" rather than null. LoadSalesOrdersAsync's own
    // "if (shiftId is not null)" then filtered to ShiftId == "", which matches no order ever, while
    // every sibling report (top-items, product-hourly, category-sales, delivery-outcomes, tax,
    // refunds, food-cost, expenses) has no shiftId parameter at all and read the same rows
    // correctly - exactly the "headline is zero, everything below it is real" symptom. The query
    // segment is now included only when a shift filter is actually requested.
    public Task<ApiResult<Falah.Application.Reports.SalesReportDto>> GetSalesReportAsync(string actorUserId, DateOnly? from, DateOnly? to, string? shiftId = null, CancellationToken ct = default) =>
        ReadAsync<Falah.Application.Reports.SalesReportDto>(() => _http.GetAsync(
            $"/api/reports/sales?actorUserId={Uri.EscapeDataString(actorUserId)}&from={Day(from)}&to={Day(to)}" +
            (string.IsNullOrEmpty(shiftId) ? "" : $"&shiftId={Uri.EscapeDataString(shiftId)}"), ct), ct);

    public Task<ApiResult<Falah.Application.Reports.ExpenseReportDto>> GetExpenseReportAsync(string actorUserId, DateOnly? from, DateOnly? to, CancellationToken ct = default) =>
        ReadAsync<Falah.Application.Reports.ExpenseReportDto>(() => _http.GetAsync(
            $"/api/reports/expenses?actorUserId={Uri.EscapeDataString(actorUserId)}&from={Day(from)}&to={Day(to)}", ct), ct);

    public Task<ApiResult<Falah.Application.Reports.TaxReportDto>> GetTaxReportAsync(string actorUserId, DateOnly? from, DateOnly? to, CancellationToken ct = default) =>
        ReadAsync<Falah.Application.Reports.TaxReportDto>(() => _http.GetAsync(
            $"/api/reports/tax?actorUserId={Uri.EscapeDataString(actorUserId)}&from={Day(from)}&to={Day(to)}", ct), ct);

    public Task<ApiResult<IReadOnlyList<Falah.Application.Reports.TopSellingItemDto>>> GetTopItemsAsync(string actorUserId, DateOnly? from, DateOnly? to, CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<Falah.Application.Reports.TopSellingItemDto>>(() => _http.GetAsync(
            $"/api/reports/top-items?actorUserId={Uri.EscapeDataString(actorUserId)}&from={Day(from)}&to={Day(to)}", ct), ct);

    public Task<ApiResult<Falah.Application.Reports.SlowSellingReportDto>> GetSlowItemsAsync(string actorUserId, DateOnly? from, DateOnly? to, CancellationToken ct = default) =>
        ReadAsync<Falah.Application.Reports.SlowSellingReportDto>(() => _http.GetAsync(
            $"/api/reports/slow-items?actorUserId={Uri.EscapeDataString(actorUserId)}&from={Day(from)}&to={Day(to)}", ct), ct);

    public Task<ApiResult<IReadOnlyList<Falah.Application.Reports.ProductHourlySalesDto>>> GetProductHourlySalesAsync(string actorUserId, DateOnly? from, DateOnly? to, CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<Falah.Application.Reports.ProductHourlySalesDto>>(() => _http.GetAsync(
            $"/api/reports/product-hourly?actorUserId={Uri.EscapeDataString(actorUserId)}&from={Day(from)}&to={Day(to)}", ct), ct);

    public Task<ApiResult<IReadOnlyList<Falah.Application.Reports.CategorySalesDto>>> GetCategorySalesAsync(string actorUserId, DateOnly? from, DateOnly? to, CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<Falah.Application.Reports.CategorySalesDto>>(() => _http.GetAsync(
            $"/api/reports/category-sales?actorUserId={Uri.EscapeDataString(actorUserId)}&from={Day(from)}&to={Day(to)}", ct), ct);

    public Task<ApiResult<Falah.Application.Reports.DeliveryOutcomesReportDto>> GetDeliveryOutcomesAsync(string actorUserId, DateOnly? from, DateOnly? to, CancellationToken ct = default) =>
        ReadAsync<Falah.Application.Reports.DeliveryOutcomesReportDto>(() => _http.GetAsync(
            $"/api/reports/delivery-outcomes?actorUserId={Uri.EscapeDataString(actorUserId)}&from={Day(from)}&to={Day(to)}", ct), ct);

    public Task<ApiResult<IReadOnlyList<Falah.Application.Reports.SignificantActionDto>>> GetSignificantActionsAsync(string actorUserId, DateOnly? from, DateOnly? to, CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<Falah.Application.Reports.SignificantActionDto>>(() => _http.GetAsync(
            $"/api/reports/significant-actions?actorUserId={Uri.EscapeDataString(actorUserId)}&from={Day(from)}&to={Day(to)}", ct), ct);

    public Task<ApiResult<IReadOnlyList<Falah.Application.Reports.ShiftSummaryDto>>> GetShiftsHistoryAsync(string actorUserId, CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<Falah.Application.Reports.ShiftSummaryDto>>(() => _http.GetAsync(
            $"/api/reports/shifts?actorUserId={Uri.EscapeDataString(actorUserId)}", ct), ct);

    public Task<ApiResult<Falah.Application.Reports.ShiftSummaryDto>> GetShiftSummaryAsync(string shiftId, string actorUserId, CancellationToken ct = default) =>
        ReadAsync<Falah.Application.Reports.ShiftSummaryDto>(() => _http.GetAsync(
            $"/api/reports/shifts/{Uri.EscapeDataString(shiftId)}?actorUserId={Uri.EscapeDataString(actorUserId)}", ct), ct);

    public Task<ApiResult<IReadOnlyList<Falah.Application.Reports.RefundActivityDto>>> GetRefundActivityAsync(string actorUserId, DateOnly? from, DateOnly? to, CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<Falah.Application.Reports.RefundActivityDto>>(() => _http.GetAsync(
            $"/api/reports/refunds?actorUserId={Uri.EscapeDataString(actorUserId)}&from={Day(from)}&to={Day(to)}", ct), ct);

    public Task<ApiResult<Falah.Application.Reports.FoodCostReportDto>> GetFoodCostReportAsync(string actorUserId, DateOnly? from, DateOnly? to, CancellationToken ct = default) =>
        ReadAsync<Falah.Application.Reports.FoodCostReportDto>(() => _http.GetAsync(
            $"/api/reports/food-cost?actorUserId={Uri.EscapeDataString(actorUserId)}&from={Day(from)}&to={Day(to)}", ct), ct);

    // ---------------- Delivery dispatch (drivers, board, assignment, outcomes, settlement) ----------------

    /// <summary>UI-REQ-001: one driver's statement for one business day and payment filter.</summary>
    public Task<ApiResult<Falah.Application.Delivery.DriverDailyStatementDto>> GetDriverDailyStatementAsync(
        string driverId, DateOnly businessDate, string? paymentFilter, CancellationToken ct = default) =>
        ReadAsync<Falah.Application.Delivery.DriverDailyStatementDto>(() => _http.GetAsync(
            $"/api/delivery/drivers/{Uri.EscapeDataString(driverId)}/daily-statement?businessDate={businessDate:yyyy-MM-dd}"
            + (string.IsNullOrWhiteSpace(paymentFilter) || paymentFilter == "all" ? "" : $"&paymentFilter={Uri.EscapeDataString(paymentFilter)}"), ct), ct);

    public sealed record PrintQueuedResult(string PrintJobId, bool WasReplayed);

    /// <summary>Queues the statement's paper (summary or detailed); a replay of the same request id is the same job.</summary>
    public Task<ApiResult<PrintQueuedResult>> PrintDriverDailyStatementAsync(
        string driverId, Falah.Application.Delivery.PrintDriverDailyStatementRequest request, CancellationToken ct = default) =>
        SendAsync<PrintQueuedResult>(() => _http.PostAsJsonAsync($"/api/delivery/drivers/{Uri.EscapeDataString(driverId)}/daily-statement/print", request, ct), ct);
    public Task<ApiResult<IReadOnlyList<DriverDto>>> GetActiveDriversAsync(CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<DriverDto>>(() => _http.GetAsync("/api/delivery/drivers", ct), ct);

    public Task<ApiResult<IReadOnlyList<DriverDto>>> GetAllDriversAsync(CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<DriverDto>>(() => _http.GetAsync("/api/delivery/drivers/all", ct), ct);

    public Task<ApiResult<DriverDto>> CreateDriverAsync(CreateDriverRequest request, CancellationToken ct = default) =>
        SendAsync<DriverDto>(() => _http.PostAsJsonAsync("/api/delivery/drivers", request, ct), ct);

    /// <summary>Owner decision 2026-11-25 (audit U24): sets or clears a driver's phone.</summary>
    public Task<ApiResult<DriverDto>> SetDriverPhoneAsync(SetDriverPhoneRequest request, CancellationToken ct = default) =>
        SendAsync<DriverDto>(() => _http.PutAsJsonAsync($"/api/delivery/drivers/{Uri.EscapeDataString(request.DriverId)}/phone", request, ct), ct);

    public Task<ApiResult<DriverDto>> SetDriverActiveAsync(SetDriverActiveRequest request, CancellationToken ct = default) =>
        SendAsync<DriverDto>(() => _http.PostAsJsonAsync($"/api/delivery/drivers/{Uri.EscapeDataString(request.DriverId)}/set-active", request, ct), ct);

    /// <summary>Every delivery still in play, including the `New` ones a checkout just created -
    /// the live board. See DeliveryQueryService.ListDispatchBoardAsync.</summary>
    public Task<ApiResult<IReadOnlyList<DeliveryDto>>> GetDispatchBoardAsync(CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<DeliveryDto>>(() => _http.GetAsync("/api/delivery/board", ct), ct);

    /// <summary>FIN-0051: cancel a cash-on-delivery order before it is handed to a driver.</summary>
    /// <summary>Owner, 2026-11-27: edit a delivery order before it leaves - same number, marked «معدّل».</summary>
    public Task<ApiResult<AmendDeliveryOrderResult>> AmendDeliveryOrderAsync(AmendDeliveryOrderRequest request, CancellationToken ct = default) =>
        SendAsync<AmendDeliveryOrderResult>(() => _http.PostAsJsonAsync("/api/orders/amend-delivery", request, ct), ct);

    public Task<ApiResult<CancelUndispatchedDeliveryResult>> CancelUndispatchedDeliveryAsync(CancelUndispatchedDeliveryRequest request, CancellationToken ct = default) =>
        SendAsync<CancelUndispatchedDeliveryResult>(() => _http.PostAsJsonAsync("/api/orders/cancel-undispatched-delivery", request, ct), ct);

    public Task<ApiResult<bool>> MarkDeliveryReadyAsync(MarkDeliveryReadyRequest request, CancellationToken ct = default) =>
        SendEmptyAsync(() => _http.PostAsJsonAsync($"/api/delivery/{Uri.EscapeDataString(request.DeliveryId)}/ready", request, ct), ct);

    public Task<ApiResult<AssignDeliveryResult>> AssignDeliveryAsync(AssignDeliveryRequest request, CancellationToken ct = default) =>
        SendAsync<AssignDeliveryResult>(() => _http.PostAsJsonAsync($"/api/delivery/{Uri.EscapeDataString(request.DeliveryId)}/assign", request, ct), ct);

    public Task<ApiResult<ReassignDeliveryResult>> ReassignDeliveryAsync(ReassignDeliveryRequest request, CancellationToken ct = default) =>
        SendAsync<ReassignDeliveryResult>(() => _http.PostAsJsonAsync($"/api/delivery/{Uri.EscapeDataString(request.DeliveryId)}/reassign", request, ct), ct);

    public Task<ApiResult<RecordDeliveryResultResult>> RecordDeliveryResultAsync(RecordDeliveryResultRequest request, CancellationToken ct = default) =>
        SendAsync<RecordDeliveryResultResult>(() => _http.PostAsJsonAsync($"/api/delivery/{Uri.EscapeDataString(request.DeliveryId)}/result", request, ct), ct);

    public Task<ApiResult<SettleDriverCustodyResult>> SettleDriverCustodyAsync(SettleDriverCustodyRequest request, CancellationToken ct = default) =>
        SendAsync<SettleDriverCustodyResult>(() => _http.PostAsJsonAsync($"/api/delivery/drivers/{Uri.EscapeDataString(request.DriverId)}/settle", request, ct), ct);

    public Task<ApiResult<DriverAccountDto>> GetDriverAccountAsync(string driverId, CancellationToken ct = default) =>
        ReadAsync<DriverAccountDto>(() => _http.GetAsync($"/api/delivery/drivers/{Uri.EscapeDataString(driverId)}/account", ct), ct);

    /// <summary>One driver's figures over a Cairo business-date range. The instants are escaped, not
    /// interpolated raw: a round-trip DateTimeOffset carries a "+00:00" offset, and a bare "+" in a
    /// query string decodes as a SPACE, which silently turns the range into an unparseable value and
    /// the whole report into zeros.</summary>
    public Task<ApiResult<DriverStatisticsDto>> GetDriverStatisticsAsync(
        string driverId, string period, DateOnly? fromDate = null, DateOnly? toDate = null, CancellationToken ct = default) =>
        ReadAsync<DriverStatisticsDto>(() => _http.GetAsync(
            $"/api/delivery/drivers/{Uri.EscapeDataString(driverId)}/statistics?period={period}" +
            (fromDate is { } first ? $"&fromDate={first:yyyy-MM-dd}" : "") + (toDate is { } last ? $"&toDate={last:yyyy-MM-dd}" : ""), ct), ct);

    public Task<ApiResult<IReadOnlyList<DeliveryEventDto>>> GetDeliveryTimelineAsync(string deliveryId, CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<DeliveryEventDto>>(() => _http.GetAsync($"/api/delivery/{Uri.EscapeDataString(deliveryId)}/timeline", ct), ct);

    public async Task<ApiResult<OrderDetailsDto>> LookupOrderByNumberAsync(string orderNumber, CancellationToken ct = default)
    {
        return await ReadAsync<OrderDetailsDto>(() => _http.GetAsync($"/api/orders/lookup?orderNumber={Uri.EscapeDataString(orderNumber)}", ct), ct);
    }

    /// <summary>Every order a typed number can mean (it restarts each shift): the till lets the cashier choose when there are several.</summary>
    public Task<ApiResult<List<OrderMatchDto>>> LookupOrderMatchesAsync(string orderNumber, CancellationToken ct = default) =>
        ReadAsync<List<OrderMatchDto>>(() => _http.GetAsync($"/api/orders/lookup-matches?orderNumber={Uri.EscapeDataString(orderNumber)}", ct), ct);

    public async Task<ApiResult<OrderDetailsDto>> GetOrderAsync(string orderId, CancellationToken ct = default)
    {
        return await ReadAsync<OrderDetailsDto>(() => _http.GetAsync($"/api/orders/{Uri.EscapeDataString(orderId)}", ct), ct);
    }

    public async Task<ApiResult<IssueManagerApprovalResult>> IssueManagerApprovalAsync(IssueManagerApprovalRequest request, CancellationToken ct = default)
    {
        return await SendAsync<IssueManagerApprovalResult>(() => _http.PostAsJsonAsync("/api/approvals/issue", request, ct), ct);
    }

    public async Task<ApiResult<AddExpenseResult>> AddExpenseAsync(AddExpenseRequest request, CancellationToken ct = default)
    {
        return await SendAsync<AddExpenseResult>(() => _http.PostAsJsonAsync("/api/expenses", request, ct), ct);
    }

    public Task<ApiResult<IReadOnlyList<ExpenseDto>>> GetShiftExpensesAsync(string actorUserId, string shiftId, CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<ExpenseDto>>(() => _http.GetAsync(
            $"/api/expenses?actorUserId={Uri.EscapeDataString(actorUserId)}&shiftId={Uri.EscapeDataString(shiftId)}", ct), ct);

    public Task<ApiResult<EditExpenseResult>> EditExpenseAsync(EditExpenseRequest request, CancellationToken ct = default) =>
        SendAsync<EditExpenseResult>(() => _http.PutAsJsonAsync($"/api/expenses/{Uri.EscapeDataString(request.ExpenseId)}", request, ct), ct);

    public Task<ApiResult<DeleteExpenseResult>> DeleteExpenseAsync(DeleteExpenseRequest request, CancellationToken ct = default) =>
        SendAsync<DeleteExpenseResult>(() => _http.PostAsJsonAsync($"/api/expenses/{Uri.EscapeDataString(request.ExpenseId)}/delete", request, ct), ct);

    /// <summary>AUD-04: cancels a mistaken expense by a linked reversal while its shift is open.</summary>
    public async Task<ApiResult<ReverseExpenseResult>> ReverseExpenseAsync(ReverseExpenseRequest request, CancellationToken ct = default)
    {
        return await SendAsync<ReverseExpenseResult>(() => _http.PostAsJsonAsync($"/api/expenses/{Uri.EscapeDataString(request.ExpenseId)}/reverse", request, ct), ct);
    }

    // ---------------- Cashier Operations (Safe Drop / Cash In-Out / Cash Drawer / Cash Count / Reprint) ----------------

    public async Task<ApiResult<SafeDropResult>> SafeDropAsync(SafeDropRequest request, CancellationToken ct = default)
    {
        return await SendAsync<SafeDropResult>(() => _http.PostAsJsonAsync("/api/treasury/safe-drop", request, ct), ct);
    }

    public async Task<ApiResult<CashierCashMovementResult>> CashierCashMovementAsync(CashierCashMovementRequest request, CancellationToken ct = default)
    {
        return await SendAsync<CashierCashMovementResult>(() => _http.PostAsJsonAsync("/api/cash-drawer/cash-movement", request, ct), ct);
    }

    public async Task<ApiResult<CashDrawerOpenDto>> OpenCashDrawerAsync(OpenCashDrawerRequest request, CancellationToken ct = default)
    {
        return await SendAsync<CashDrawerOpenDto>(() => _http.PostAsJsonAsync("/api/cash-drawer/open", request, ct), ct);
    }

    public sealed record TreasuryBalanceDto(string AccountId, long BalancePiastres);

    /// <summary>Read-only, no side effects - "Cash Count" from the Cashier Operations menu is
    /// literally this call against "tre-drawer", not a bespoke calculation kept in sync by hand.</summary>
    public async Task<ApiResult<TreasuryBalanceDto>> GetTreasuryBalanceAsync(string accountId, CancellationToken ct = default)
    {
        return await ReadAsync<TreasuryBalanceDto>(() => _http.GetAsync($"/api/treasury/balance?accountId={Uri.EscapeDataString(accountId)}", ct), ct);
    }

    public async Task<ApiResult<CreatePrintJobsResult>> CreatePrintJobsAsync(string orderId, CreatePrintJobsRequest request, CancellationToken ct = default)
    {
        return await SendAsync<CreatePrintJobsResult>(() => _http.PostAsJsonAsync($"/api/orders/{Uri.EscapeDataString(orderId)}/print-jobs", request, ct), ct);
    }

    /// <summary>Prints a shift slip or an expense voucher again. The server queues a marked print
    /// job and audits it; nothing about the shift or the expense itself changes.</summary>
    /// <summary>UI-REQ-002: the frozen closing statement, its composed paper and the paper's print status.</summary>
    public Task<ApiResult<Falah.Application.Shifts.ShiftCloseStatementResponse>> GetShiftCloseStatementAsync(string shiftId, CancellationToken ct = default) =>
        ReadAsync<Falah.Application.Shifts.ShiftCloseStatementResponse>(() => _http.GetAsync($"/api/shifts/{Uri.EscapeDataString(shiftId)}/close-statement", ct), ct);

    public async Task<ApiResult<CreatePrintJobsResult>> ReprintDocumentAsync(ReprintDocumentRequest request, CancellationToken ct = default)
    {
        return await SendAsync<CreatePrintJobsResult>(() => _http.PostAsJsonAsync("/api/print-jobs/reprint-document", request, ct), ct);
    }
}
