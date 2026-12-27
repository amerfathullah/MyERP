import { Component, inject, OnInit, signal, computed, effect, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ReactiveFormsModule, FormBuilder } from '@angular/forms';
import { ActivatedRoute } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { EInvoiceService } from '../../proxy/einvoice/einvoice.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { LhdnStatusBadgeComponent } from '../../shared/components/lhdn-status-badge/lhdn-status-badge.component';
import type { LhdnStatusReportItemDto, LhdnVatReportDto } from '../../proxy/einvoice/models';
import { firstDayOfYearLocalDate, todayLocalDate } from '../../shared/utils/date-defaults.util';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-einvoice-status-report',
  standalone: true,
  imports: [CommonModule, ReactiveFormsModule, PageModule, LhdnStatusBadgeComponent, LocalizationPipe],
  templateUrl: './einvoice-status-report.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./einvoice-status-report.component.scss'],
})
export class EinvoiceStatusReportComponent implements OnInit {
  private fb = new FormBuilder();
  private einvoiceService = inject(EInvoiceService);
  private companyContext = inject(CompanyContextService, { optional: true });
  private route = inject(ActivatedRoute);
  private toaster = inject(ToasterService, { optional: true });
  private initialized = false;

  companyCurrency = computed(() => this.companyContext?.currentCurrency?.() || 'MYR');

  filters = this.fb.group({
    fromDate: [firstDayOfYearLocalDate()],
    toDate: [todayLocalDate()],
    status: [''],
    reportType: ['sales']
  });

  statusReportData = signal<LhdnStatusReportItemDto[]>([]);
  vatReportData = signal<LhdnVatReportDto | null>(null);
  isLoading = signal(false);

  constructor() {
    effect(() => {
      this.companyContext?.currentCompanyId?.();
      if (this.initialized) {
        this.generate();
      }
    });
  }

  ngOnInit(): void {
    this.companyContext?.load?.();
    this.initialized = true;
    const status = this.route.snapshot.queryParamMap.get('status');
    const reportType = this.route.snapshot.queryParamMap.get('reportType');
    const patch: Record<string, string> = {};
    if (status) patch['status'] = status;
    if (reportType === 'sales' || reportType === 'purchase' || reportType === 'vat') {
      patch['reportType'] = reportType;
    }
    if (Object.keys(patch).length > 0) {
      this.filters.patchValue(patch);
    }
    this.generate();
  }

  generate(): void {
    const { fromDate, toDate, status, reportType } = this.filters.getRawValue();
    if (fromDate && toDate && fromDate > toDate) {
      this.toaster?.error('::MyERP:00011');
      return;
    }

    this.isLoading.set(true);
    const companyId = this.companyContext?.currentCompanyId?.() || null;

    if (reportType === 'vat') {
      this.statusReportData.set([]);
      this.einvoiceService.getVatReport({
        companyId,
        fromDate: fromDate || null,
        toDate: toDate || null,
      }).subscribe({
        next: (res) => {
          this.vatReportData.set(res);
          this.isLoading.set(false);
        },
        error: (err: any) => { this.isLoading.set(false); this.handleError(err); },
      });
    } else if (reportType === 'purchase') {
      this.vatReportData.set(null);
      this.einvoiceService.getPurchaseStatusReport({
        companyId,
        fromDate: fromDate || null,
        toDate: toDate || null,
        status: status || null,
      }).subscribe({
        next: (res) => {
          this.statusReportData.set(res ?? []);
          this.isLoading.set(false);
        },
        error: (err: any) => { this.isLoading.set(false); this.handleError(err); },
      });
    } else {
      this.vatReportData.set(null);
      this.einvoiceService.getSalesStatusReport({
        companyId,
        fromDate: fromDate || null,
        toDate: toDate || null,
        status: status || null,
      }).subscribe({
        next: (res) => {
          this.statusReportData.set(res ?? []);
          this.isLoading.set(false);
        },
        error: (err: any) => { this.isLoading.set(false); this.handleError(err); },
      });
    }
  }

  private handleError(err: any): void {
    this.toaster?.error(extractAbpErrorMessage(err, '::FailedToLoadEInvoiceReport'));
  }
}

