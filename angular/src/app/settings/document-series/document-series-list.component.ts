import { Component, inject, signal, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { LocalizationPipe } from '@abp/ng.core';
import { DocumentSeriesService } from '../../proxy/core/document-series.service';
import type { CreateDocumentSeriesDto, DocumentSeriesDto } from '../../proxy/core/models';
import { ToasterService } from '@abp/ng.theme.shared';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  standalone: true,
  selector: 'app-document-series-list',
  imports: [CommonModule, FormsModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="container-fluid my-3">
      <div class="card">
        <div class="card-header d-flex justify-content-between align-items-center">
          <h5 class="mb-0"><i class="fas fa-hashtag me-2"></i>{{ '::DocumentSeries' | abpLocalization }}</h5>
          <button class="btn btn-primary btn-sm" (click)="showForm = !showForm">
            <i class="fas fa-plus me-1"></i>{{ '::New' | abpLocalization }}
          </button>
        </div>
        <div class="card-body">
          @if (showForm) {
            <div class="border rounded p-3 mb-3 bg-light">
              <div class="row g-2">
                <div class="col-md-3">
                  <label class="form-label">{{ '::Name' | abpLocalization }}</label>
                  <input class="form-control form-control-sm" [(ngModel)]="newItem.name" [placeholder]="'::Placeholder:DocumentSeriesName' | abpLocalization" />
                </div>
                <div class="col-md-3">
                  <label class="form-label">{{ '::DocumentType' | abpLocalization }}</label>
                  <input class="form-control form-control-sm" [(ngModel)]="newItem.documentType" [placeholder]="'::Placeholder:DocumentType' | abpLocalization" />
                </div>
                <div class="col-md-2">
                  <label class="form-label">{{ '::Prefix' | abpLocalization }}</label>
                  <input class="form-control form-control-sm" [(ngModel)]="newItem.prefix" [placeholder]="'::Placeholder:SeriesPrefix' | abpLocalization" />
                </div>
                <div class="col-md-2">
                  <label class="form-label">{{ '::PadDigits' | abpLocalization }}</label>
                  <input class="form-control form-control-sm" type="number" [(ngModel)]="newItem.numberPadding" />
                </div>
                <div class="col-md-2 d-flex align-items-end">
                  <button class="btn btn-primary btn-sm" (click)="save()"><i class="fas fa-save me-1"></i>{{ '::Save' | abpLocalization }}</button>
                </div>
              </div>
            </div>
          }
          @if (items().length === 0) {
            <div class="text-center text-muted py-4">
              <i class="fas fa-hashtag fa-2x mb-2"></i>
              <p>{{ '::NoDocumentSeriesYet' | abpLocalization }}</p>
            </div>
          } @else {
            <table class="table table-hover table-sm">
              <thead><tr>
                <th>{{ '::DocumentType' | abpLocalization }}</th>
                <th>{{ '::Prefix' | abpLocalization }}</th>
                <th>{{ '::CurrentValue' | abpLocalization }}</th>
                <th>{{ '::PadDigits' | abpLocalization }}</th>
              </tr></thead>
              <tbody>
                @for (item of items(); track item.id) {
                  <tr>
                    <td><code>{{ item.documentType }}</code></td>
                    <td><code>{{ item.prefix }}</code></td>
                    <td>{{ item.currentNumber ?? 0 }}</td>
                    <td>{{ item.numberPadding ?? 0 }}</td>
                  </tr>
                }
              </tbody>
            </table>
          }
        </div>
      </div>
    </div>
  `
})
export class DocumentSeriesListComponent implements OnInit {
  private seriesService = inject(DocumentSeriesService);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService);

  items = signal<DocumentSeriesDto[]>([]);
  showForm = false;
  newItem: CreateDocumentSeriesDto = this.blankItem();

  private blankItem(): CreateDocumentSeriesDto {
    return { name: '', documentType: '', prefix: '', numberPadding: 5 };
  }

  ngOnInit() { this.load(); }

  load() {
    this.seriesService.getList({ skipCount: 0, maxResultCount: 200, sorting: '' }).subscribe({
      next: res => this.items.set(res.items ?? []),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  save() {
    if (!this.newItem.name || !this.newItem.documentType || !this.newItem.prefix) return;
    const companyId = this.companyContext.currentCompanyId();
    if (!companyId) { this.toaster.warn('::PleaseSelectCompanyFirst'); return; }
    this.seriesService.create({ ...this.newItem, companyId }).subscribe({
      next: () => { this.toaster.success('::SuccessfullySaved'); this.showForm = false; this.newItem = this.blankItem(); this.load(); },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }
}
