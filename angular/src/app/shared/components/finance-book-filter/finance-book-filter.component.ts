import { ChangeDetectionStrategy, Component, Input, OnChanges, computed, inject, signal } from '@angular/core';
import { FormControl, ReactiveFormsModule } from '@angular/forms';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { FinanceBookService } from '../../../proxy/accounting/finance-book.service';
import type { FinanceBookDto } from '../../../proxy/accounting/models';
import { extractAbpErrorMessage } from '../../utils/abp-error.util';

/**
 * Finance book of a ledger report, by name. An empty value covers the company's default book,
 * which is why that book is the first choice and not listed again. Hidden for companies without books.
 */
@Component({
  selector: 'app-finance-book-filter',
  standalone: true,
  imports: [ReactiveFormsModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    @if (books().length > 0) {
      <label class="form-label" [class.small]="small" for="report-finance-book">{{ '::FinanceBook' | abpLocalization }}</label>
      <select id="report-finance-book" class="form-select" [class.form-select-sm]="small" [formControl]="control">
        <option value="">@if (defaultBook(); as book) { {{ book.name }} ({{ '::Default' | abpLocalization }}) } @else { — }</option>
        @for (book of otherBooks(); track book.id) {
          <option [value]="book.name">{{ book.name }}</option>
        }
      </select>
    }
  `,
})
export class FinanceBookFilterComponent implements OnChanges {
  private financeBookService = inject(FinanceBookService);
  private toaster = inject(ToasterService);

  @Input() companyId?: string | null;
  @Input({ required: true }) control!: FormControl<string | null>;
  @Input() small = false;

  books = signal<FinanceBookDto[]>([]);
  defaultBook = computed(() => this.books().find(b => b.isDefault));
  otherBooks = computed(() => this.books().filter(b => !b.isDefault));

  private loadedFor?: string | null;

  ngOnChanges(): void {
    const companyId = this.companyId;
    if (companyId === this.loadedFor) return;

    // Books belong to one company.
    if (this.loadedFor) this.control.setValue('');
    this.loadedFor = companyId;
    this.books.set([]);
    if (!companyId) return;

    this.financeBookService.getList({ companyId, skipCount: 0, maxResultCount: 1000, sorting: 'name asc' }).subscribe({
      next: res => { if (companyId === this.loadedFor) this.books.set(res.items ?? []); },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }
}
