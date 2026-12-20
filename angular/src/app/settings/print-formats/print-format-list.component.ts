import { Component, OnInit, inject, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { RouterModule } from '@angular/router';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { PrintFormatService } from '../../proxy/settings/print-format.service';
import { PrintFormatDto } from '../../proxy/settings/models';
import { PageEvent, PaginationComponent } from '../../shared/components/pagination/pagination.component';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-print-format-list',
  standalone: true,
  imports: [CommonModule, RouterModule, LocalizationPipe, PaginationComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="card">
      <div class="card-header d-flex justify-content-between align-items-center">
        <h5 class="card-title">{{ '::PrintFormats' | abpLocalization }}</h5>
        <a routerLink="/settings/print-formats/new" class="btn btn-primary btn-sm">{{ '::NewPrintFormat' | abpLocalization }}</a>
      </div>
      <div class="card-body">
        <table class="table table-bordered">
          <thead>
            <tr>
              <th>{{ '::Name' | abpLocalization }}</th>
              <th>{{ '::DocumentType' | abpLocalization }}</th>
              <th>{{ '::IsDefault' | abpLocalization }}</th>
            </tr>
          </thead>
          <tbody>
            @for (format of formats; track format.id) {
              <tr>
                <td>
                  <a [routerLink]="['/settings/print-formats', format.id]">{{ format.name }}</a>
                </td>
                <td>{{ format.documentType }}</td>
                <td>
                  <span class="badge" [ngClass]="format.isDefault ? 'bg-success' : 'bg-secondary'">
                    {{ (format.isDefault ? '::Yes' : '::No') | abpLocalization }}
                  </span>
                </td>
              </tr>
            }
          </tbody>
        </table>
        <app-pagination
          [totalCount]="totalCount"
          [pageSize]="pageSize"
          [currentPage]="currentPage"
          (pageChange)="onPageChange($event)">
        </app-pagination>
      </div>
    </div>
  `
})
export class PrintFormatListComponent implements OnInit {
  private service = inject(PrintFormatService);
  private toaster = inject(ToasterService);

  formats: PrintFormatDto[] = [];
  totalCount = 0;
  pageSize = 20;
  currentPage = 0;

  ngOnInit() {
    this.load();
  }

  onPageChange(event: PageEvent) {
    this.currentPage = event.pageIndex;
    this.pageSize = event.pageSize;
    this.load();
  }

  load() {
    this.service.getList({
      maxResultCount: this.pageSize,
      skipCount: this.currentPage * this.pageSize,
    }).subscribe({
      next: res => {
        this.formats = res.items ?? [];
        this.totalCount = res.totalCount ?? 0;
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }
}
