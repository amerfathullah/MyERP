import { CompanyCurrencyPipe } from '../../../shared/pipes/company-currency.pipe';
import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { ItemSalesService } from '../../../proxy/sales/item-sales.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';
import { exportToCsv } from '../../../shared/utils/csv-export';
import type { ItemSalesLineDto } from '../../../proxy/sales/models';
import { extractAbpErrorMessage } from '../../../shared/utils/abp-error.util';

import { formatLocalDate, todayLocalDate } from '../../../shared/utils/date-defaults.util';
@Component({
  selector: 'app-item-sales-report',
  standalone: true,
  imports: [CompanyCurrencyPipe, CommonModule, FormsModule, PageModule, LocalizationPipe],
  templateUrl: './item-sales-report.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./item-sales-report.component.scss'],
})
export class ItemSalesReportComponent implements OnInit {
  private itemSalesService = inject(ItemSalesService);
  private companyContext = inject(CompanyContextService);
  private toaster = inject(ToasterService);

  items = signal<ItemSalesLineDto[]>([]);
  isLoading = signal(false);
  totalRevenue = signal(0);
  totalQty = signal(0);
  uniqueItems = signal(0);

  dateFrom = formatLocalDate(new Date(Date.now() - 90 * 86400000));
  dateTo = todayLocalDate();

  ngOnInit(): void {
    this.loadReport();
  }

  loadReport(): void {
    const companyId = this.companyContext.currentCompanyId();
    if (!companyId) return;

    this.isLoading.set(true);
    this.itemSalesService.getReport({ companyId, fromDate: this.dateFrom, toDate: this.dateTo } as any).subscribe({
      next: (result) => {
        this.items.set(result.items ?? []);
        this.totalRevenue.set(result.totalRevenue ?? 0);
        this.totalQty.set(result.totalQty ?? 0);
        this.uniqueItems.set(result.uniqueItems ?? 0);
        this.isLoading.set(false);
      },
      error: (err: any) => { this.isLoading.set(false); this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')); },
    });
  }

  exportCsv(): void {
    exportToCsv('item-sales-summary.csv', this.items(), [
      'itemName', 'totalQty', 'totalRevenue', 'averageRate', 'invoiceCount',
    ]);
  }
}
