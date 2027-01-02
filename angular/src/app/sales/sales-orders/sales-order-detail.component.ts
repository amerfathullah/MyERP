import { Component, computed, inject, OnDestroy, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ManufacturingService } from '../../proxy/controllers/manufacturing.service';
import { DocumentEmailService } from '../../proxy/sales/document-email.service';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe, LocalizationService, PermissionService } from '@abp/ng.core';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { FormsModule } from '@angular/forms';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import type { Observable, Subscription } from 'rxjs';
import { CompanyService } from '../../proxy/core/company.service';
import { SalesOrderService } from '../../proxy/sales/sales-order.service';
import { LoadingOverlayComponent } from '../../shared/components/loading-overlay/loading-overlay.component';
import { DocumentWorkflowComponent, WorkflowAction } from '../../shared/components/document-workflow/document-workflow.component';
import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { DraftLinkGuardComponent } from '../../shared/components/draft-link-guard/draft-link-guard.component';
import { SalesOrderAmendmentService } from '../../proxy/sales/sales-order-amendment.service';
import { DocumentConversionService } from '../../proxy/sales/document-conversion.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { StockBalanceService } from '../../proxy/inventory/stock-balance.service';
import { StockReservationService } from '../../proxy/inventory/stock-reservation.service';
import { ProformaInvoiceService } from '../../proxy/sales/proforma-invoice.service';
import { ApprovalWorkflowService } from '../../proxy/workflow/approval-workflow.service';
import type { ApprovalRequestDto } from '../../proxy/workflow/dtos/models';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';
import { SalesOrderPrintLayoutComponent } from '../../shared/components/so-print-layout/so-print-layout.component';
import { CompanyCurrencyPipe } from '../../shared/pipes/company-currency.pipe';
import { SalesTeamCardComponent } from '../../shared/components/sales-team-card/sales-team-card.component';
import { DocumentPrintService } from '../../proxy/core/document-print.service';
import { downloadPdfFromResult } from '../../shared/utils/pdf-download.util';
import type { ProformaInvoiceDto, ProformedTotalsDto, SalesOrderDto, DeliveryScheduleEntryDto, SalesTeamAllocationInputDto } from '../../proxy/sales/models';
import { extractAbpErrorMessage, extractAbpErrorOrNull } from '../../shared/utils/abp-error.util';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';

@Component({
  selector: 'app-sales-order-detail',
  standalone: true,
  imports: [
    CommonModule, DocumentWorkflowComponent, LoadingOverlayComponent, StatusBadgeComponent, PageModule, LocalizationPipe, BreadcrumbComponent, ActivityLogComponent, RouterLink, DraftLinkGuardComponent, SalesOrderPrintLayoutComponent, FormsModule, DocumentConnectionsComponent, CompanyCurrencyPipe, SalesTeamCardComponent],
  templateUrl: './sales-order-detail.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./sales-order-detail.component.scss'],
})
export class SalesOrderDetailComponent implements OnInit, OnDestroy {
  private routeSub?: Subscription;
  private route = inject(ActivatedRoute);
  private router = inject(Router);
  private service = inject(SalesOrderService);
  private conversionService = inject(DocumentConversionService);
  private supplierService = inject(SupplierService);
  private manufacturingService = inject(ManufacturingService);
  private confirmation = inject(ConfirmationService);
  private documentEmailService = inject(DocumentEmailService);
  private stockBalanceService = inject(StockBalanceService);
  private stockReservationService = inject(StockReservationService);
  private proformaService = inject(ProformaInvoiceService);
  private approvalWorkflowService = inject(ApprovalWorkflowService);
  private amendmentService = inject(SalesOrderAmendmentService);
  private toaster = inject(ToasterService);
  private documentPrintService = inject(DocumentPrintService);
  private companyService = inject(CompanyService);
  private salesOrderService = inject(SalesOrderService);
  private permissionService = inject(PermissionService, { optional: true });
  private l = inject(LocalizationService);

  order: SalesOrderDto | null = null;
  deliverySchedule = signal<any[]>([]);
  orderPayments = signal<any[]>([]);
  proformaInvoices = signal<ProformaInvoiceDto[]>([]);
  proformedTotals = signal<ProformedTotalsDto[]>([]);
  documentApprovals = signal<ApprovalRequestDto[]>([]);
  itemStock = signal<Record<string, number>>({});
  itemColumns = ['description', 'quantity', 'unitPrice', 'taxAmount', 'lineTotal'];

  // Print layout data
  companyName = '';
  companyTin = '';
  companySst = '';
  companyAddress = '';

  // Draft Link Guard state
  showDraftGuard = signal(false);
  draftGuardTarget = signal<'DeliveryNote' | 'SalesInvoice' | null>(null);
  private pendingConversionAction: (() => void) | null = null;

  // Partial Delivery Selection state
  showDeliverySelection = signal(false);
  deliverySelectionItems = signal<{ salesOrderItemId?: string; itemId: string; description: string; pendingQty: number; deliverQty: number; selected: boolean }[]>([]);
  allDeliveryItemsSelected = computed(() => this.deliverySelectionItems().length > 0 && this.deliverySelectionItems().every(i => i.selected));
  deliveryItemsReadyCount = computed(() => this.deliverySelectionItems().filter(i => i.selected && i.deliverQty > 0).length);
  untilDeliveryDate = signal<string>(todayLocalDate());
  isCreatingDN = signal(false);

  // Purchase Order Selection state
  showPoSelection = signal(false);
  suppliers = signal<Array<{ id?: string; name?: string }>>([]);
  poSelectionItems = signal<Array<{ salesOrderItemId: string; itemId: string; description: string; pendingQty: number; supplierId: string; selected: boolean }>>([]);
  allPoItemsSelected = computed(() => this.poSelectionItems().length > 0 && this.poSelectionItems().every(i => i.selected));
  poItemsReadyCount = computed(() => this.poSelectionItems().filter(i => i.selected && !!i.supplierId).length);
  isCreatingPO = signal(false);

  // Update Items inline editing state (per ERPNext update_child_qty_rate)
  isEditingItems = signal(false);
  editableItems = signal<Array<{ itemId: string; quantity: number; unitPrice: number; description: string; deliveredQty: number; uom?: string; conversionFactor?: number }>>([]);
  removedItemIds = signal<string[]>([]);
  isSavingItems = signal(false);

  // Delivery Schedule Generator state
  showScheduleGenerator = signal(false);
  scheduleFrequency = 'Monthly';
  scheduleItemId = '';
  isGeneratingSchedule = signal(false);

  showEmailDialog = false;
  emailRecipient = '';
  emailCc = '';
  emailAttachPdf = true;
  emailSending = false;

  isActiveOrder(): boolean {
    const s = this.order?.status;
    return s === 'ToDeliverAndBill' || s === 'ToDeliver' || s === 'ToBill';
  }

  isDeliveryOverdue(): boolean {
    if (!this.order?.deliveryDate || !this.isActiveOrder()) return false;
    if (this.order.status === 'ToBill') return false; // already delivered
    const deliveryDate = new Date(this.order.deliveryDate);
    const today = new Date();
    today.setHours(0, 0, 0, 0);
    return deliveryDate < today;
  }

  overdueDays(): number {
    if (!this.order?.deliveryDate) return 0;
    const deliveryDate = new Date(this.order.deliveryDate);
    const today = new Date();
    today.setHours(0, 0, 0, 0);
    return Math.max(0, Math.floor((today.getTime() - deliveryDate.getTime()) / (1000 * 60 * 60 * 24)));
  }

  /** Per-item delivery progress percentage (capped at 100%) */
  getItemDeliveryPct(row: any): number {
    if (!row.quantity || row.quantity <= 0) return 0;
    return Math.min(100, ((row.deliveredQty ?? 0) / row.quantity) * 100);
  }

  /** Per-item billing progress percentage (capped at 100%) */
  getItemBilledPct(row: any): number {
    if (!row.quantity || row.quantity <= 0) return 0;
    return Math.min(100, ((row.billedQty ?? 0) / row.quantity) * 100);
  }

  /** Pending qty rounded to 4 decimals to prevent float-precision comparison drift (ERPNext 3fc1fd394f). */
  getRoundedPendingQty(row: any): number {
    return Math.round(((row?.quantity ?? 0) - (row?.deliveredQty ?? 0)) * 10000) / 10000;
  }

  /** Stock sufficiency check comparing available stock against rounded pending qty (ERPNext 3fc1fd394f). */
  isStockSufficient(row: any): boolean {
    if (!row?.itemId) return false;
    const stock = this.itemStock()[row.itemId];
    if (stock === undefined) return false;
    return stock >= this.getRoundedPendingQty(row);
  }

  /** Per-item delivery date overdue check: past due + not fully delivered */
  isItemOverdue(row: any): boolean {
    if (!row.deliveryDate) return false;
    const dueDate = new Date(row.deliveryDate);
    dueDate.setHours(0, 0, 0, 0);
    const today = new Date();
    today.setHours(0, 0, 0, 0);
    return dueDate < today && this.getRoundedPendingQty(row) > 0;
  }

  getTimelineSteps(): { label: string; icon: string; completed: boolean; active: boolean; date?: string }[] {
    const o = this.order;
    if (!o) return [];
    const perDel = o.perDelivered ?? 0;
    const perBill = o.perBilled ?? 0;
    return [
      { label: this.l.instant('::Ordered'), icon: 'fa fa-clipboard-check', completed: true, active: false, date: o.orderDate },
      { label: this.l.instant('::Delivered'), icon: 'fa fa-truck', completed: perDel >= 100, active: perDel > 0 && perDel < 100, date: o.firstDeliveryDate ?? undefined },
      { label: this.l.instant('::Billed'), icon: 'fa fa-file-invoice', completed: perBill >= 100, active: perBill > 0 && perBill < 100, date: o.firstBilledDate ?? undefined },
      { label: this.l.instant('::Paid'), icon: 'fa fa-circle-check', completed: o.status === 'Completed', active: (o as any).advancePaid > 0 && o.status !== 'Completed', date: o.firstPaymentDate ?? undefined },
    ];
  }

  generateDeliverySchedule(): void {
    if (!this.order?.id || !this.scheduleItemId) return;
    this.isGeneratingSchedule.set(true);
    this.salesOrderService.generateDeliverySchedule(this.order.id, this.scheduleItemId, this.scheduleFrequency).subscribe({
      next: () => {
        this.toaster.success('::SuccessfullyGenerated');
        this.isGeneratingSchedule.set(false);
        this.showScheduleGenerator.set(false);
        // Reload schedule entries
        this.salesOrderService.getDeliverySchedule(this.order!.id!).subscribe({
          next: (entries) => this.deliverySchedule.set(entries ?? []),
          error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
        });
      },
      error: (err: any) => {
        this.isGeneratingSchedule.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      }
    });
  }

  get workflowActions(): WorkflowAction[] {
    if (!this.order) return [];
    const actions: WorkflowAction[] = [];
    const s = this.order.status;

    if (s === 'Draft') {
      actions.push({ name: 'submit', label: this.l.instant('::Submit'), icon: 'paper-plane', color: 'primary' });
    }
    if (s !== 'Draft' && s !== 'Cancelled' && s !== 'Closed' &&
        (s === 'ToDeliverAndBill' || s === 'ToDeliver' || !!this.order.hasOverDeliverableRows)) {
      actions.push({ name: 'delivery', label: this.l.instant('::CreateDeliveryNote'), icon: 'truck', color: 'info' });
    }
    if (s === 'ToDeliverAndBill' || s === 'ToBill') {
      actions.push({ name: 'invoice', label: this.l.instant('::CreateInvoice'), icon: 'file-invoice', color: 'info' });
    }
    if (s === 'ToDeliverAndBill' || s === 'ToDeliver' || s === 'ToBill') {
      actions.push({ name: 'payment', label: this.l.instant('::MakePayment'), icon: 'money-bill', color: 'info' });
      const canCreatePr = this.permissionService?.getGrantedPolicy('MyERP.PaymentEntries.Create') ?? true;
      if (canCreatePr) {
        actions.push({ name: 'payment_request', label: this.l.instant('::CreatePaymentRequest'), icon: 'credit-card', color: 'primary' });
      }
      actions.push({ name: 'pick_list', label: this.l.instant('::CreatePickList'), icon: 'clipboard-list', color: 'info' });
      actions.push({ name: 'work_order', label: this.l.instant('::MakeWorkOrder'), icon: 'industry', color: 'info' });
      actions.push({ name: 'batch_work_orders', label: this.l.instant('::CreateAllWorkOrders'), icon: 'gears', color: 'info' });
      actions.push({ name: 'production_plan', label: this.l.instant('::CreateProductionPlan'), icon: 'chart-gantt', color: 'info' });
      actions.push({ name: 'material_request', label: this.l.instant('::MaterialRequest'), icon: 'box-open', color: 'info' });
      actions.push({ name: 'purchase_order', label: this.l.instant('::CreatePurchaseOrder'), icon: 'cart-plus', color: 'info' });
      const canCreatePo = this.permissionService?.getGrantedPolicy('MyERP.PurchaseOrders.Create') ?? true;
      if (this.order.canCreateInterCompanyPurchaseOrder && canCreatePo) {
        actions.push({ name: 'inter_company_po', label: this.l.instant('::InterCompanyPurchaseOrder'), icon: 'building', color: 'info' });
      }
      if (this.permissionService?.getGrantedPolicy('MyERP.MaintenanceSchedules.Create') ?? true) {
        actions.push({ name: 'maintenance_schedule', label: this.l.instant('::MaintenanceSchedule'), icon: 'wrench', color: 'info' });
      }
      // Per ERPNext sales_order.js & commit 6968367cbc: show Reserve / Unreserve only to users who can write the order
      const canEditOrder = this.permissionService?.getGrantedPolicy('MyERP.SalesOrders.Edit') ?? true;
      if (canEditOrder) {
        if (s === 'ToDeliverAndBill' || s === 'ToDeliver') {
          actions.push({ name: 'reserve_stock', label: this.l.instant('::ReserveStock'), icon: 'lock', color: 'outline-primary' });
        }
        actions.push({ name: 'cancel_reservations', label: this.l.instant('::CancelStockReservations'), icon: 'unlock', color: 'outline-danger' });
      }
    }
    if (s !== 'Draft' && s !== 'Cancelled') {
      actions.push({ name: 'sendEmail', label: this.l.instant('::SendEmail'), icon: 'envelope', color: 'secondary' });
    }
    if (s !== 'Draft' && s !== 'Cancelled' && s !== 'Completed' && s !== 'Closed') {
      actions.push({ name: 'close', label: this.l.instant('::Close'), icon: 'lock', color: 'warning' });
      actions.push({ name: 'cancel', label: this.l.instant('::Cancel'), icon: 'ban', color: 'danger' });
    }
    if (s === 'Closed') {
      actions.push({ name: 'reopen', label: this.l.instant('::Reopen'), icon: 'lock-open', color: 'primary' });
    }
    if (s === 'Cancelled') {
      actions.push({ name: 'amend', label: this.l.instant('::Amend'), icon: 'file-circle-plus', color: 'success' });
    }
    return actions;
  }

  ngOnInit(): void {
    if (this.route.paramMap) {
      this.routeSub = this.route.paramMap.subscribe(params => {
        const id = params.get('id');
        if (id) this.loadOrder(id);
      });
    } else {
      const id = this.route.snapshot?.paramMap?.get('id');
      if (id) this.loadOrder(id);
    }
  }

  ngOnDestroy(): void {
    this.routeSub?.unsubscribe();
  }

  private loadOrder(id: string): void {
    this.deliverySchedule.set([]);
    this.orderPayments.set([]);
    this.proformaInvoices.set([]);
    this.proformedTotals.set([]);
    this.documentApprovals.set([]);
    this.service.get(id).subscribe((result) => {
      this.order = result;
      this.loadCompanyData(result.companyId);
      // Load delivery schedule entries
      this.salesOrderService.getDeliverySchedule(id).subscribe({
        next: (entries) => this.deliverySchedule.set(entries ?? []),
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
      });
      // Load linked payment entries
      this.salesOrderService.getOrderPayments(id).subscribe({
        next: (payments) => this.orderPayments.set(payments ?? []),
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
      });
      // Load per-item stock availability for active orders
      if (result.status !== 'Draft' && result.status !== 'Cancelled' && result.items?.length) {
        this.loadItemStockAvailability(result.items);
      }
      // Load Proforma Invoices & Proformed Totals only when user has Proforma/SalesInvoice read permission (ERPNext PR #72990)
      if (this.permissionService?.getGrantedPolicy('MyERP.SalesInvoices') ?? true) {
        this.proformaService.getForSalesOrder(id).subscribe({
          next: (list) => this.proformaInvoices.set(list ?? []),
          error: () => this.proformaInvoices.set([]),
        });
        this.proformaService.getProformedTotals(id).subscribe({
          next: (totals) => this.proformedTotals.set(totals ?? []),
          error: () => this.proformedTotals.set([]),
        });
      }
      this.approvalWorkflowService.getDocumentApprovals('SalesOrder', id).subscribe({
        next: (res) => this.documentApprovals.set(res?.items ?? []),
        error: () => this.documentApprovals.set([]),
      });
    });
  }

  savingSalesTeam = signal(false);
  editingSalesTeam = signal(false);

  onSaveSalesTeam(rows: SalesTeamAllocationInputDto[]): void {
    if (!this.order?.id) return;
    this.savingSalesTeam.set(true);
    this.salesOrderService.updateSalesTeam(this.order.id, rows).subscribe({
      next: updated => {
        this.order = updated;
        this.savingSalesTeam.set(false);
        this.editingSalesTeam.set(false);
        this.toaster.success('::SuccessfullyUpdated');
      },
      error: (err: any) => {
        this.savingSalesTeam.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  approvalStatusLabel(status: number | undefined): string {
    const map: Record<number, string> = { 0: 'Pending', 1: 'Approved', 2: 'Rejected', 3: 'Cancelled' };
    return map[status ?? 0] ?? 'Unknown';
  }

  approvalStatusBadge(status: number | undefined): string {
    const map: Record<number, string> = { 0: 'bg-warning text-dark', 1: 'bg-success', 2: 'bg-danger', 3: 'bg-secondary' };
    return map[status ?? 0] ?? 'bg-secondary';
  }

  printOrder(): void {
    window.print();
  }

  downloadPdf(): void {
    if (!this.order?.id) return;
    this.documentPrintService.getSalesOrderPrint(this.order.id).subscribe({
      next: (result) => {
        if (!downloadPdfFromResult(result, 'sales-order.pdf')) {
          this.toaster.error('::OperationFailed');
        }
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  private loadCompanyData(companyId: string | undefined): void {
    if (!companyId) return;
    this.companyService.get(companyId).subscribe({
      next: (company) => {
        this.companyName = company.name || '';
        this.companyTin = company.taxId || '';
        this.companySst = company.sstRegistrationNumber || '';
        this.companyAddress = company.address || '';
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
    });
  }

  private loadItemStockAvailability(items: any[]): void {
    const itemIds = [...new Set(items.map((i: any) => i.itemId).filter(Boolean))];
    if (!itemIds.length) return;
    // Fetch stock balance and aggregate per-item across warehouses
    this.stockBalanceService.getStockBalance({ maxResultCount: 500, skipCount: 0, sorting: '' } as any).subscribe({
      next: (res: any) => {
        const stockMap: Record<string, number> = {};
        for (const bin of (res.items ?? [])) {
          const key = bin.itemId;
          if (key && itemIds.includes(key)) {
            stockMap[key] = (stockMap[key] ?? 0) + (bin.actualQty ?? 0);
          }
        }
        this.itemStock.set(stockMap);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
    });
  }

  onWorkflowAction(action: string): void {
    const id = this.order!.id!;
    switch (action) {
      case 'submit':
        this.runAction(this.service.submit(id), '::SuccessfullySubmitted', '::SubmitFailed');
        break;
      case 'delivery':
        this.openDeliverySelection();
        break;
      case 'invoice':
        this.initiateConversion('SalesInvoice', () => {
          this.conversionService.convertSalesOrderToSalesInvoice(id).subscribe({
            next: (inv) => this.router.navigate(['/sales/invoices', inv.id]),
            error: (err) => this.toaster.error(extractAbpErrorMessage(err, '::ConversionFailed')),
          });
        });
        break;
      case 'payment':
        this.router.navigate(['/accounting/payments/new'], {
          queryParams: {
            partyType: 'Customer',
            partyId: this.order!.customerId,
            againstOrderType: 'SalesOrder',
            againstOrderId: id,
            companyId: this.order!.companyId,
          }
        });
        break;
      case 'payment_request':
        this.router.navigate(['/accounting/payment-requests/new'], {
          queryParams: { referenceDoctype: 'SalesOrder', referenceId: id },
        });
        break;
      case 'work_order':
        this.router.navigate(['/manufacturing/work-orders/new'], {
          queryParams: { salesOrderId: id, companyId: this.order!.companyId }
        });
        break;
      case 'batch_work_orders':
        this.manufacturingService.createWorkOrdersFromSalesOrder(id).subscribe({
          next: (result) => {
            if (result.createdCount && result.createdCount > 0) {
              this.toaster.success(this.l.instant('::WorkOrdersCreated', result.createdCount.toString()));
            }
            if (result.skippedCount && result.skippedCount > 0) {
              this.toaster.info(this.l.instant('::ItemsSkippedNoBom', result.skippedCount.toString()));
            }
            this.reloadAfterAction();
          },
          error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
        });
        break;
      case 'production_plan':
        this.router.navigate(['/manufacturing/production-plans/new'], {
          queryParams: { salesOrderId: id, companyId: this.order!.companyId }
        });
        break;
      case 'material_request':
        this.conversionService.convertSalesOrderToMaterialRequest(id).subscribe({
          next: (mrId) => {
            this.toaster.success('::MaterialRequestCreated');
            // responseType:'text' on this endpoint returns the raw JSON-quoted string, not a parsed value
            this.router.navigate(['/purchasing/material-requests', mrId.replace(/^"|"$/g, '')]);
          },
          error: (err) => this.toaster.error(extractAbpErrorMessage(err, '::ConversionFailed')),
        });
        break;
      case 'pick_list':
        this.conversionService.convertSalesOrderToPickList(id).subscribe({
          next: (pickListId) => {
            this.toaster.success('::PickListCreated');
            this.router.navigate(['/inventory/pick-lists', pickListId.replace(/^"|"$/g, '')]);
          },
          error: (err) => this.toaster.error(extractAbpErrorMessage(err, '::ConversionFailed')),
        });
        break;
      case 'purchase_order':
        this.openPoSelection();
        break;
      case 'inter_company_po':
        this.salesOrderService.createInterCompanyPurchaseOrder(id).subscribe({
          next: (po) => {
            this.toaster.success('::SuccessfullyCreated');
            this.router.navigate(['/purchasing/orders', po.id]);
          },
          error: (err: any) => {
            const reason = extractAbpErrorOrNull(err);
            this.toaster.error(reason || '::OperationFailed');
          },
        });
        break;
      case 'maintenance_schedule':
        this.router.navigate(['/maintenance/schedules/new'], { queryParams: { salesOrderId: id } });
        break;
      case 'reserve_stock':
        this.stockReservationService.reserveForOrder(id).subscribe({
          next: (entries) => {
            const count = entries?.length ?? 0;
            this.toaster.success(count > 0 ? this.l.instant('::StockReservedSuccessfully') : '::SuccessfullySaved');
            this.reloadAfterAction();
          },
          error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
        });
        break;
      case 'cancel_reservations':
        this.confirmation.warn('::CancelReservationsConfirmation', '::AreYouSure').subscribe((status) => {
          if (status !== Confirmation.Status.confirm) return;
          this.stockReservationService.cancelForOrder(id).subscribe({
            next: () => {
              this.toaster.success('::ReservationsCancelled');
              this.reloadAfterAction();
            },
            error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
          });
        });
        break;
      case 'close':
        this.service.close(id).subscribe({ next: () => this.reloadAfterAction(), error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')) });
        break;
      case 'reopen':
        this.service.reopen(id).subscribe({ next: () => this.reloadAfterAction(), error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')) });
        break;
      case 'cancel':
        this.confirmation.warn('::CancelConfirmation', '::AreYouSure').subscribe((status) => {
          if (status === Confirmation.Status.confirm) {
            this.runAction(this.service.cancel(id), '::SuccessfullyCancelled', '::CancelFailed');
          }
        });
        break;
      case 'amend':
        this.amendmentService.amend(id).subscribe({
          next: (amendedId) => this.router.navigate(['/sales/orders', amendedId]),
        });
        break;
      case 'sendEmail':
        this.openSendEmailDialog();
        break;
    }
  }

  /** Reloads only once the action is done, so the page never shows the status from before it. */
  private runAction(request: Observable<unknown>, done: string, failed: string): void {
    request.subscribe({
      next: () => {
        this.toaster.success(done);
        this.reloadAfterAction();
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, failed)),
    });
  }

  private reloadAfterAction(): void {
    this.service.get(this.order!.id!).subscribe({
      next: (r) => { this.order = r; },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
    });
  }

  /** Triggers the draft link guard check before executing a conversion action. */
  private initiateConversion(targetDocType: 'DeliveryNote' | 'SalesInvoice', action: () => void): void {
    this.pendingConversionAction = action;
    this.draftGuardTarget.set(targetDocType);
    this.showDraftGuard.set(true);
  }

  /** Called when DraftLinkGuard confirms safe to proceed (no drafts or user clicked "Create Anyway"). */
  onDraftGuardProceed(): void {
    this.showDraftGuard.set(false);
    this.draftGuardTarget.set(null);
    if (this.pendingConversionAction) {
      this.pendingConversionAction();
      this.pendingConversionAction = null;
    }
  }

  /** Called when user cancels the conversion from the draft guard warning. */
  onDraftGuardCancelled(): void {
    this.showDraftGuard.set(false);
    this.draftGuardTarget.set(null);
    this.pendingConversionAction = null;
  }

  deleteOrder(): void {
    this.confirmation.warn('::DeleteConfirmation', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.service.delete(this.order!.id!).subscribe({
        next: () => this.router.navigate(['/sales/orders']),
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    });
  }

  openSendEmailDialog(): void {
    this.emailRecipient = (this.order as any)?.customerEmail || '';
    this.emailCc = '';
    this.emailAttachPdf = true;
    this.showEmailDialog = true;
  }

  sendEmail(): void {
    if (!this.emailRecipient) {
      this.toaster.warn('::PleaseEnterRecipientEmail');
      return;
    }
    this.emailSending = true;
    this.documentEmailService.sendSalesOrderEmail({
      documentId: this.order!.id,
      recipientEmail: this.emailRecipient,
      ccEmails: this.emailCc ? this.emailCc.split(',').map((e: string) => e.trim()) : null,
      attachPdf: this.emailAttachPdf,
    } as any).subscribe({
      next: () => {
        this.toaster.success('::SuccessfullySent');
        this.showEmailDialog = false;
        this.emailSending = false;
      },
      error: (err: any) => {
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
        this.emailSending = false;
      },
    });
  }

  cancelEmailDialog(): void {
    this.showEmailDialog = false;
  }

  // --- Partial Delivery Selection ---

  /** Opens the per-item delivery selection panel */
  openDeliverySelection(): void {
    if (!this.order?.items?.length) return;
    const items = this.order.items
      .filter((i: any) => {
        const pending = Math.round(((i.quantity ?? 0) - (i.deliveredQty ?? 0)) * 10000) / 10000;
        const maxDeliverable = i.maxDeliverableQty ?? i.quantity ?? 0;
        const overDeliverable = Math.round((maxDeliverable - (i.deliveredQty ?? 0)) * 10000) / 10000;
        return pending > 0 || overDeliverable > 0;
      })
      .map((i: any) => {
        const pending = Math.max(0, Math.round(((i.quantity ?? 0) - (i.deliveredQty ?? 0)) * 10000) / 10000);
        const maxDeliverable = i.maxDeliverableQty ?? i.quantity ?? 0;
        const overDeliverable = Math.max(0, Math.round((maxDeliverable - (i.deliveredQty ?? 0)) * 10000) / 10000);
        const availableQty = pending > 0 ? pending : overDeliverable;
        return {
          salesOrderItemId: i.id,
          itemId: i.itemId ?? i.id,
          description: i.description || i.itemName || '—',
          pendingQty: availableQty,
          deliverQty: availableQty,
          selected: true,
        };
      });
    if (items.length === 0) {
      this.toaster.info('::AllItemsAlreadyDelivered');
      return;
    }
    this.deliverySelectionItems.set(items);
    this.showDeliverySelection.set(true);
  }

  /** Toggles select-all for delivery items */
  toggleAllDeliveryItems(checked: boolean): void {
    this.deliverySelectionItems.update(items =>
      items.map(i => ({ ...i, selected: checked, deliverQty: checked ? i.pendingQty : 0 }))
    );
  }

  /** Toggles individual delivery item selection */
  toggleDeliveryItem(index: number, checked: boolean): void {
    this.deliverySelectionItems.update(items =>
      items.map((item, i) => i === index ? { ...item, selected: checked, deliverQty: checked ? item.pendingQty : 0 } : item)
    );
  }

  /** Updates deliver qty for an item */
  updateDeliverQty(index: number, qty: number): void {
    this.deliverySelectionItems.update(items =>
      items.map((item, i) => i === index ? { ...item, deliverQty: Math.min(Math.max(0, qty), item.pendingQty), selected: qty > 0 } : item)
    );
  }

  /** Whether any items are selected for delivery */
  hasDeliverySelection(): boolean {
    return this.deliverySelectionItems().some(i => i.selected && i.deliverQty > 0);
  }

  /** Cancel partial delivery selection */
  cancelDeliverySelection(): void {
    this.showDeliverySelection.set(false);
    this.deliverySelectionItems.set([]);
  }

  /** Open PO creation selection dialog from Sales Order items */
  openPoSelection(): void {
    if (!this.order?.items) return;
    const rows = this.order.items
      .filter((i: any) => !i.isClosed && !!i.id && ((i.quantity ?? 0) - (i.orderedQty ?? 0)) > 0)
      .map((i: any) => ({
        salesOrderItemId: i.id!,
        itemId: i.itemId ?? i.id!,
        description: i.description || '—',
        pendingQty: Math.max(0, (i.quantity ?? 0) - (i.orderedQty ?? 0)),
        supplierId: i.supplierId ?? '',
        selected: true,
      }));
    if (rows.length === 0) {
      this.toaster.info('::AllItemsAlreadyOrdered');
      return;
    }
    if (this.suppliers().length === 0) {
      this.supplierService.getList({ maxResultCount: 200, skipCount: 0, sorting: '' } as any).subscribe({
        next: (res: any) => this.suppliers.set(res.items ?? []),
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
      });
    }
    this.poSelectionItems.set(rows);
    this.showPoSelection.set(true);
  }

  toggleAllPoItems(checked: boolean): void {
    this.poSelectionItems.update(items => items.map(i => ({ ...i, selected: checked })));
  }

  togglePoItem(index: number, checked: boolean): void {
    this.poSelectionItems.update(items => items.map((item, idx) => idx === index ? { ...item, selected: checked } : item));
  }

  updatePoItemSupplier(index: number, supplierId: string): void {
    this.poSelectionItems.update(items =>
      items.map((item, idx) => idx === index ? { ...item, supplierId, selected: !!supplierId || item.selected } : item)
    );
  }

  hasValidPoSelection(): boolean {
    const selected = this.poSelectionItems().filter(i => i.selected);
    return selected.length > 0 && selected.every(i => !!i.supplierId);
  }

  cancelPoSelection(): void {
    this.showPoSelection.set(false);
    this.poSelectionItems.set([]);
  }

  confirmCreatePurchaseOrders(): void {
    const selected = this.poSelectionItems()
      .filter(i => i.selected && !!i.supplierId)
      .map(i => ({ salesOrderItemId: i.salesOrderItemId, supplierId: i.supplierId }));

    if (!selected.length) {
      this.toaster.warn('::AssignSupplierForSelectedItems');
      return;
    }

    this.isCreatingPO.set(true);
    const id = this.order!.id!;
    this.conversionService.convertSalesOrderToPurchaseOrders(id, selected).subscribe({
      next: (poIds: string[]) => {
        this.isCreatingPO.set(false);
        this.showPoSelection.set(false);
        this.poSelectionItems.set([]);
        if (poIds?.length === 1) {
          this.toaster.success(this.l.instant('::SuccessfullyCreated'));
          this.router.navigate(['/purchasing/orders', poIds[0]]);
        } else {
          this.toaster.success(this.l.instant('::PurchaseOrdersCreated', String(poIds?.length ?? 0)));
          this.router.navigate(['/purchasing/orders']);
        }
      },
      error: (err: any) => {
        this.isCreatingPO.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::ConversionFailed'));
      },
    });
  }

  /** Execute partial delivery: create DN with selected items */
  confirmPartialDelivery(): void {
    const selectedItems = this.deliverySelectionItems()
      .filter(i => i.selected && i.deliverQty > 0)
      .map(i => ({ salesOrderItemId: i.salesOrderItemId ?? i.itemId, quantity: i.deliverQty }));

    if (!selectedItems.length) {
      this.toaster.warn('::NoItemsSelected');
      return;
    }

    this.isCreatingDN.set(true);
    const id = this.order!.id!;

    // Use draft link guard check before creating
    this.initiateConversion('DeliveryNote', () => {
      this.conversionService.convertSalesOrderToDeliveryNote(id, selectedItems as any).subscribe({
        next: (dn) => {
          this.isCreatingDN.set(false);
          this.showDeliverySelection.set(false);
          this.toaster.success('::SuccessfullyCreated');
          this.router.navigate(['/sales/delivery-notes', dn.id]);
        },
        error: (err) => {
          this.isCreatingDN.set(false);
          this.toaster.error(extractAbpErrorMessage(err, '::ConversionFailed'));
        },
      });
    });
  }

  /** Quick action: deliver ALL pending items without selection */
  deliverAll(): void {
    const id = this.order!.id!;
    this.isCreatingDN.set(true);
    this.initiateConversion('DeliveryNote', () => {
      this.conversionService.convertSalesOrderToDeliveryNote(id).subscribe({
        next: (dn) => {
          this.isCreatingDN.set(false);
          this.showDeliverySelection.set(false);
          this.router.navigate(['/sales/delivery-notes', dn.id]);
        },
        error: (err) => {
          this.isCreatingDN.set(false);
          this.toaster.error(extractAbpErrorMessage(err, '::ConversionFailed'));
        },
      });
    });
  }

  /** Partial delivery filtered by item/order delivery cutoff date */
  deliverByDate(): void {
    const id = this.order!.id!;
    const untilDate = this.untilDeliveryDate();
    if (!untilDate) return;
    this.initiateConversion('DeliveryNote', () => {
      this.isCreatingDN.set(true);
      this.conversionService.convertSalesOrderToDeliveryNoteByDate(id, untilDate).subscribe({
        next: (dn) => {
          this.isCreatingDN.set(false);
          this.showDeliverySelection.set(false);
          this.toaster.success('::SuccessfullyCreated');
          this.router.navigate(['/sales/delivery-notes', dn.id]);
        },
        error: (err) => {
          this.isCreatingDN.set(false);
          this.toaster.error(extractAbpErrorMessage(err, '::ConversionFailed'));
        },
      });
    });
  }

  // --- Update Items (post-submit editing) ---

  canUpdateItems(): boolean {
    if (!this.order) return false;
    const s = this.order.status;
    return s === 'ToDeliverAndBill' || s === 'ToDeliver' || s === 'ToBill';
  }

  startEditingItems(): void {
    if (!this.order?.items) return;
    this.editableItems.set(
      this.order.items
        .filter((item: any) => !item.isClosed && !item.closed)
        .map((item: any) => ({
          itemId: item.id ?? item.itemId,
          quantity: item.quantity,
          unitPrice: item.unitPrice,
          description: item.description,
          deliveredQty: item.deliveredQty ?? 0,
        }))
    );
    this.removedItemIds.set([]);
    this.isEditingItems.set(true);
  }

  cancelEditingItems(): void {
    this.isEditingItems.set(false);
    this.editableItems.set([]);
    this.removedItemIds.set([]);
  }

  /** Mark a row for removal (blocked server-side if already delivered/billed). */
  removeEditableItem(itemId: string): void {
    this.editableItems.set(this.editableItems().filter(i => i.itemId !== itemId));
    this.removedItemIds.set([...this.removedItemIds(), itemId]);
  }

  /**
   * Updates conversionFactor on the matched Update Items row while ignoring stale async responses
   * for a UOM the row no longer holds (ERPNext PR #72657, commit 70d2c8602d).
   */
  applyEditableItemConversionFactor(rowItemId: string, requestedUom: string, newConversionFactor: number): boolean {
    const rows = this.editableItems();
    const target = rows.find(r => r.itemId === rowItemId);
    if (!target || target.uom !== requestedUom || target.conversionFactor === newConversionFactor) {
      return false;
    }

    this.editableItems.set(
      rows.map(r => (r.itemId === rowItemId ? { ...r, conversionFactor: newConversionFactor } : r))
    );
    return true;
  }

  saveItemUpdates(): void {
    if (!this.order?.id) return;
    this.isSavingItems.set(true);
    const payload = {
      items: this.editableItems().map(item => ({
        itemId: item.itemId,
        quantity: item.quantity,
        unitPrice: item.unitPrice,
      })),
      removedItemIds: this.removedItemIds(),
    };
    this.service.updateItems(this.order.id, payload).subscribe({
      next: (res) => {
        this.toaster.success(this.l.instant('::ItemsUpdatedSuccessfully'));
        for (const warning of res?.warnings ?? []) {
          this.toaster.warn(warning);
        }
        this.isEditingItems.set(false);
        this.isSavingItems.set(false);
        this.removedItemIds.set([]);
        this.reloadAfterAction();
      },
      error: (err: any) => {
        this.isSavingItems.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }
}
