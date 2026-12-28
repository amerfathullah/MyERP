import { CompanyCurrencyPipe } from '../../shared/pipes/company-currency.pipe';
import { Component, inject, OnInit, signal, computed, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { ItemPickerComponent } from '../../shared/components/item-picker/item-picker.component';
import { CustomerService } from '../../proxy/sales/customer.service';
import { ProjectService } from '../../proxy/projects/project.service';
import { TimesheetService } from '../../proxy/projects/timesheet.service';
import type { CustomerDto } from '../../proxy/sales/models';
import type { ProjectDto, TimesheetDto, UnbilledTimesheetSummaryDto } from '../../proxy/projects/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

/**
 * Turns unbilled time into a draft Sales Invoice: for a customer or project over a date range, or for one
 * timesheet (`?timesheetId=`). Per ERPNext "Fetch Timesheet" and Timesheet > Create Sales Invoice.
 */
@Component({
  selector: 'app-timesheet-billing',
  standalone: true,
  imports: [CompanyCurrencyPipe, CommonModule, FormsModule, RouterModule, PageModule, LocalizationPipe, ItemPickerComponent],
  templateUrl: './timesheet-billing.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./timesheet-billing.component.scss'],
})
export class TimesheetBillingComponent implements OnInit {
  private timesheetService = inject(TimesheetService);
  private toaster = inject(ToasterService);
  private router = inject(Router);
  private route = inject(ActivatedRoute, { optional: true });
  private companyContext = inject(CompanyContextService);
  private customerService = inject(CustomerService);
  private projectService = inject(ProjectService, { optional: true });

  /** Set when billing one timesheet. */
  timesheet = signal<TimesheetDto | null>(null);
  unbilledItems = signal<UnbilledTimesheetSummaryDto[]>([]);
  customers = signal<CustomerDto[]>([]);
  projects = signal<ProjectDto[]>([]);
  isLoading = signal(false);
  isBilling = signal(false);
  companyId = '';
  customerId = '';
  projectId = '';
  itemId: string | null = null;
  fromDate = '';
  toDate = '';
  totalHours = computed(() => this.unbilledItems().reduce((s, i) => s + (i.totalHours ?? 0), 0));
  totalAmount = computed(() => this.unbilledItems().reduce((s, i) => s + (i.totalAmount ?? 0), 0));

  get canCreate(): boolean {
    return !this.isBilling() && !!this.customerId && !!this.itemId && this.unbilledItems().length > 0;
  }

  ngOnInit(): void {
    const timesheetId = this.route?.snapshot.queryParamMap.get('timesheetId');
    if (timesheetId) {
      this.timesheetService.get(timesheetId).subscribe({
        next: ts => this.useTimesheet(ts),
        error: (err: any) => this.showError(err, '::FailedToLoad'),
      });
      return;
    }
    this.companyId = this.companyContext.currentCompanyId() ?? '';
    this.loadLookups();
    this.loadUnbilled();
  }

  private useTimesheet(ts: TimesheetDto): void {
    this.timesheet.set(ts);
    this.companyId = ts.companyId ?? '';
    this.customerId = ts.customerId ?? '';
    const byActivity = new Map<string, UnbilledTimesheetSummaryDto>();
    for (const log of (ts.details ?? []).filter(d => d.isBillable && !d.salesInvoiceId && (d.billingHours ?? 0) > 0)) {
      const activityType = log.activityType ?? '';
      const row = byActivity.get(activityType) ?? { activityType, totalHours: 0, totalAmount: 0, entryCount: 0 };
      row.totalHours! += log.billingHours ?? 0;
      row.totalAmount! += (log.billingAmount ?? 0) * (ts.exchangeRate || 1);
      row.entryCount! += 1;
      byActivity.set(activityType, row);
    }
    this.unbilledItems.set([...byActivity.values()]);
    this.loadLookups();
  }

  private loadLookups(): void {
    const paging = { companyId: this.companyId || undefined, skipCount: 0, maxResultCount: 200, sorting: '' } as any;
    this.customerService.getList(paging).subscribe({
      next: res => this.customers.set(res.items ?? []),
      error: (err: any) => this.showError(err, '::FailedToLoad'),
    });
    this.projectService?.getList(paging).subscribe({
      next: res => {
        this.projects.set(res.items ?? []);
        this.suggestCustomer();
      },
      error: (err: any) => this.showError(err, '::FailedToLoad'),
    });
  }

  /** A timesheet without its own customer is usually billed to the customer of its project. */
  private suggestCustomer(): void {
    if (this.customerId) return;
    const ids = new Set((this.timesheet()?.details ?? []).map(d => d.projectId).filter(Boolean));
    const customers = new Set(this.projects().filter(p => ids.has(p.id)).map(p => p.customerId).filter(Boolean));
    if (customers.size === 1) this.customerId = [...customers][0]!;
  }

  onProjectChanged(): void {
    const customerId = this.projects().find(p => p.id === this.projectId)?.customerId;
    if (customerId) this.customerId = customerId;
    this.loadUnbilled();
  }

  loadUnbilled(): void {
    if (!this.companyId || this.timesheet()) return;

    this.isLoading.set(true);
    this.timesheetService.getUnbilledSummary(
      this.companyId, this.projectId, this.fromDate, this.toDate, this.customerId,
    ).subscribe({
      next: items => {
        this.unbilledItems.set(items ?? []);
        this.isLoading.set(false);
      },
      error: (err: any) => {
        this.isLoading.set(false);
        this.showError(err, '::FailedToLoad');
      },
    });
  }

  createInvoice(): void {
    if (!this.canCreate) return;

    this.isBilling.set(true);
    this.timesheetService.createInvoiceFromTimesheets({
      companyId: this.companyId,
      customerId: this.customerId,
      itemId: this.itemId!,
      projectId: this.projectId || undefined,
      timesheetId: this.timesheet()?.id,
      fromDate: this.fromDate || undefined,
      toDate: this.toDate || undefined,
    }).subscribe({
      next: result => {
        this.isBilling.set(false);
        this.toaster.success('::TimesheetInvoiceCreated', undefined, {
          messageLocalizationParams: [String(result.invoiceNumber ?? ''), String(result.totalHours ?? 0), String(result.totalAmount ?? 0)],
        });
        this.router.navigate(['/sales/invoices', result.invoiceId]);
      },
      error: (err: any) => {
        this.isBilling.set(false);
        this.showError(err, '::FailedToCreate');
      },
    });
  }

  private showError(err: any, fallback: string): void {
    this.toaster.error(extractAbpErrorMessage(err, fallback));
  }
}
