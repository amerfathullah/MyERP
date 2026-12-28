import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { PosClosingService } from '../../proxy/sales/pos-closing.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-pos-closing-list',
  standalone: true,
  imports: [CommonModule, RouterModule, PageModule, LocalizationPipe, StatusBadgeComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::POSClosing' | abpLocalization">
      <div class="card">
        <div class="card-header d-flex justify-content-between align-items-center">
          <span>{{ '::POSClosing' | abpLocalization }}</span>
          <a routerLink="/sales/pos-closing/new" class="btn btn-sm btn-primary">
            <i class="fa fa-plus me-1"></i>{{ '::New' | abpLocalization }}
          </a>
        </div>
        <div class="card-body">
          @if (entries().length === 0) {
            <div class="text-center text-muted py-4">
              <i class="fas fa-cash-register fa-3x mb-3 d-block"></i>
              <p>{{ '::NoRecordsFound' | abpLocalization }}</p>
            </div>
          } @else {
            <table class="table table-hover">
              <thead>
                <tr>
                  <th>{{ '::Date' | abpLocalization }}</th>
                  <th>{{ '::Invoices' | abpLocalization }}</th>
                  <th>{{ '::GrandTotal' | abpLocalization }}</th>
                  <th>{{ '::Difference' | abpLocalization }}</th>
                  <th>{{ '::Status' | abpLocalization }}</th>
                </tr>
              </thead>
              <tbody>
                @for (e of entries(); track e.id) {
                  <tr [routerLink]="['/sales/pos-closing', e.id]" class="cursor-pointer">
                    <td>{{ e.postingDate | date:'dd/MM/yyyy' }}</td>
                    <td>{{ e.invoices?.length ?? 0 }}</td>
                    <td>{{ e.grandTotal | number:'1.2-2' }}</td>
                    <td [class.text-success]="(e.totalDifference ?? 0) >= 0" [class.text-danger]="(e.totalDifference ?? 0) < 0">
                      {{ e.totalDifference | number:'1.2-2' }}
                    </td>
                    <td><app-status-badge [status]="e.status" /></td>
                  </tr>
                }
              </tbody>
            </table>
          }
        </div>
      </div>
    </abp-page>
  `,
})
export class PosClosingListComponent implements OnInit {
  private service = inject(PosClosingService);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService);
  entries = signal<any[]>([]);

  ngOnInit() {
    const companyId = this.companyContext.currentCompanyId() || undefined;
    this.service.getList({ companyId, maxResultCount: 50, skipCount: 0, sorting: '' } as any)
      .subscribe({
        next: (res) => this.entries.set(res.items ?? []),
        error: (err: any) => this.toaster.error(
          extractAbpErrorMessage(err, '::FailedToLoadData')),
      });
  }
}
