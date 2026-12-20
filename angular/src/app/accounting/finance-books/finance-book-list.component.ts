import { Component, OnInit, inject, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { LocalizationPipe } from '@abp/ng.core';
import { FinanceBookService } from '../../proxy/accounting/finance-book.service';
import { FinanceBookDto } from '../../proxy/accounting/models';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { PageEvent, PaginationComponent } from '../../shared/components/pagination/pagination.component';

@Component({
  selector: 'app-finance-book-list',
  standalone: true,
  imports: [CommonModule, FormsModule, LocalizationPipe, PaginationComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="container-fluid py-3">
      <div class="card">
        <div class="card-header d-flex justify-content-between align-items-center">
          <h5 class="mb-0">{{ '::FinanceBooks' | abpLocalization }}</h5>
          <button class="btn btn-primary btn-sm" (click)="showForm = !showForm">
            <i class="fa fa-plus me-1"></i>{{ '::NewFinanceBook' | abpLocalization }}
          </button>
        </div>

        @if (showForm) {
          <div class="card-body border-bottom bg-light">
            <div class="row g-2">
              <div class="col-md-4">
                <input type="text" class="form-control form-control-sm"
                  [(ngModel)]="newBook.name" [placeholder]="'::BookName' | abpLocalization">
              </div>
              <div class="col-md-4">
                <input type="text" class="form-control form-control-sm"
                  [(ngModel)]="newBook.description" [placeholder]="'::Description' | abpLocalization">
              </div>
              <div class="col-md-2">
                <div class="form-check mt-2">
                  <input type="checkbox" class="form-check-input" id="isDefault" [(ngModel)]="newBook.isDefault">
                  <label class="form-check-label" for="isDefault">{{ '::Default' | abpLocalization }}</label>
                </div>
              </div>
              <div class="col-md-2">
                <button class="btn btn-success btn-sm w-100" (click)="create()" [disabled]="!newBook.name">
                  <i class="fa fa-check me-1"></i>{{ '::Save' | abpLocalization }}
                </button>
              </div>
            </div>
          </div>
        }

        <div class="card-body p-0">
          @if (books().length === 0) {
            <div class="text-center py-5 text-muted">
              <i class="fa fa-book fa-2x mb-2"></i>
              <p>{{ '::NoFinanceBooksYet' | abpLocalization }}</p>
            </div>
          } @else {
            <table class="table table-hover mb-0">
              <thead>
                <tr>
                  <th>{{ '::Name' | abpLocalization }}</th>
                  <th>{{ '::Description' | abpLocalization }}</th>
                  <th>{{ '::Default' | abpLocalization }}</th>
                  <th class="text-end">{{ '::Actions' | abpLocalization }}</th>
                </tr>
              </thead>
              <tbody>
                @for (book of books(); track book.id) {
                  <tr>
                    <td class="fw-medium">{{ book.name }}</td>
                    <td class="text-muted">{{ book.description || '—' }}</td>
                    <td>
                      @if (book.isDefault) {
                        <span class="badge bg-primary">{{ '::Default' | abpLocalization }}</span>
                      }
                    </td>
                    <td class="text-end">
                      @if (!book.isDefault) {
                        <button class="btn btn-outline-primary btn-sm me-1" (click)="setDefault(book.id!)"
                          [title]="'::SetAsDefault' | abpLocalization">
                          <i class="fa fa-star"></i>
                        </button>
                      }
                      <button class="btn btn-outline-danger btn-sm" (click)="remove(book.id!)">
                        <i class="fa fa-trash"></i>
                      </button>
                    </td>
                  </tr>
                }
              </tbody>
            </table>
            <div class="px-3 pb-3">
              <app-pagination
                [totalCount]="totalCount()"
                [pageSize]="pageSize"
                [currentPage]="currentPage"
                (pageChange)="onPageChange($event)">
              </app-pagination>
            </div>
          }
        </div>
      </div>
    </div>
  `
})
export class FinanceBookListComponent implements OnInit {
  private financeBookService = inject(FinanceBookService);
  private toaster = inject(ToasterService);
  private confirmation = inject(ConfirmationService);
  private companyContext = inject(CompanyContextService);

  books = signal<FinanceBookDto[]>([]);
  totalCount = signal(0);
  pageSize = 20;
  currentPage = 0;
  showForm = false;
  newBook = { name: '', description: '', isDefault: false };

  ngOnInit() {
    this.load();
  }

  onPageChange(event: PageEvent) {
    this.currentPage = event.pageIndex;
    this.pageSize = event.pageSize;
    this.load();
  }

  load() {
    const companyId = this.companyContext.currentCompanyId() || undefined;
    this.financeBookService.getList({
      maxResultCount: this.pageSize,
      skipCount: this.currentPage * this.pageSize,
      sorting: '',
      companyId,
    } as any).subscribe({
      next: res => {
        this.books.set(res.items ?? []);
        this.totalCount.set(res.totalCount ?? 0);
      },
      error: (err: any) => this.toaster.error(this.extractErrorMessage(err, '::OperationFailed')),
    });
  }

  create() {
    const companyId = this.companyContext.currentCompanyId();
    if (!companyId || !this.newBook.name) return;

    this.financeBookService.create({
      companyId,
      name: this.newBook.name,
      description: this.newBook.description || undefined,
      isDefault: this.newBook.isDefault
    } as any).subscribe({
      next: () => {
        this.toaster.success('::SuccessfullyCreated');
        this.newBook = { name: '', description: '', isDefault: false };
        this.showForm = false;
        this.load();
      },
      error: (err: any) => this.toaster.error(this.extractErrorMessage(err, '::OperationFailed')),
    });
  }

  setDefault(id: string) {
    this.financeBookService.setDefault(id).subscribe({
      next: () => {
        this.toaster.success('::SuccessfullyUpdated');
        this.load();
      },
      error: (err: any) => this.toaster.error(this.extractErrorMessage(err, '::OperationFailed')),
    });
  }

  remove(id: string) {
    this.confirmation.warn('::DeleteConfirmation', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.financeBookService.delete(id).subscribe({
        next: () => {
          this.toaster.success('::SuccessfullyDeleted');
          this.load();
        },
        error: (err: any) => this.toaster.error(this.extractErrorMessage(err, '::OperationFailed')),
      });
    });
  }

  private extractErrorMessage(err: any, fallback: string): string {
    return err?.error?.error?.data?.detail
      || err?.error?.error?.data?.reason
      || err?.error?.error?.message
      || fallback;
  }
}
