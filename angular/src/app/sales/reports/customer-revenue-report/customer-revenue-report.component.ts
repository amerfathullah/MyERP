import { CompanyCurrencyPipe } from '../../../shared/pipes/company-currency.pipe';
import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { CustomerRevenueService } from '../../../proxy/sales/customer-revenue.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';
import { exportToCsv } from '../../../shared/utils/csv-export';
import type { CustomerRevenueLineDto } from '../../../proxy/sales/models';
import { extractAbpErrorMessage } from '../../../shared/utils/abp-error.util';

import { formatLocalDate, todayLocalDate } from '../../../shared/utils/date-defaults.util';
@Component({
  selector: 'app-customer-revenue-report',
  standalone: true,
  imports: [CompanyCurrencyPipe, CommonModule, FormsModule, RouterModule, PageModule, LocalizationPipe],
  templateUrl: './customer-revenue-report.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./customer-revenue-report.component.scss'],
})
export class CustomerRevenueReportComponent implements OnInit {
  private customerRevenueService = inject(CustomerRevenueService);
  private companyContext = inject(CompanyContextService);
  private toaster = inject(ToasterService);

  items = signal<CustomerRevenueLineDto[]>([]);
  isLoading = signal(false);
  totalRevenue = signal(0);
  totalOutstanding = signal(0);
  customerCount = signal(0);

  dateFrom = formatLocalDate(new Date(Date.now() - 90 * 86400000));
  dateTo = todayLocalDate();

  ngOnInit(): void {
    this.loadReport();
  }

  loadReport(): void {
    const companyId = this.companyContext.currentCompanyId();
    if (!companyId) return;

    this.isLoading.set(true);
    this.customerRevenueService.getReport({ companyId, fromDate: this.dateFrom, toDate: this.dateTo } as any).subscribe({
      next: (result) => {
        this.items.set(result.items ?? []);
        this.totalRevenue.set(result.totalRevenue ?? 0);
        this.totalOutstanding.set(result.totalOutstanding ?? 0);
        this.customerCount.set(result.customerCount ?? 0);
        this.isLoading.set(false);
      },
      error: (err: any) => { this.isLoading.set(false); this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')); },
    });
  }

  exportCsv(): void {
    exportToCsv('customer-revenue.csv', this.items(), [
      'customerName', 'invoiceCount', 'totalRevenue', 'totalPaid', 'totalOutstanding',
    ]);
  }
}
