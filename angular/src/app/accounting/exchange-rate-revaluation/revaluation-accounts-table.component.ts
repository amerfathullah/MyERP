import { Component, computed, input, output, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { LocalizationPipe } from '@abp/ng.core';
import type { RevaluationAccountDto } from '../../proxy/accounting/models';
import { rowKey, totals } from './exchange-rate-revaluation.util';

/** Balances of one revaluation. New rates can be changed while the document is not saved yet. */
@Component({
  selector: 'app-revaluation-accounts-table',
  standalone: true,
  imports: [CommonModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <div class="table-responsive">
      <table class="table table-sm align-middle mb-0">
        <thead class="table-light">
          <tr>
            <th>{{ '::Account' | abpLocalization }}</th>
            <th>{{ '::Party' | abpLocalization }}</th>
            <th class="text-end">{{ '::BalanceInAccountCurrency' | abpLocalization }}</th>
            <th class="text-end">{{ '::CurrentRate' | abpLocalization }}</th>
            <th class="text-end">{{ '::CurrentBalance' | abpLocalization }} ({{ companyCurrency() }})</th>
            <th class="text-end">{{ '::NewRate' | abpLocalization }}</th>
            <th class="text-end">{{ '::NewBalance' | abpLocalization }} ({{ companyCurrency() }})</th>
            <th class="text-end">{{ '::GainLoss' | abpLocalization }}</th>
          </tr>
        </thead>
        <tbody>
          @for (row of rows(); track key(row)) {
            <tr>
              <td>
                {{ row.accountName }}
                @if (row.zeroBalance) {
                  <span class="badge bg-secondary ms-1" [title]="'::ZeroBalanceHint' | abpLocalization">
                    {{ '::ZeroBalance' | abpLocalization }}
                  </span>
                }
              </td>
              <td>{{ row.partyName || '—' }}</td>
              <td class="text-end">{{ row.balanceInAccountCurrency | number: '1.2-2' }} {{ row.accountCurrency }}</td>
              <td class="text-end">{{ row.currentExchangeRate | number: '1.4-6' }}</td>
              <td class="text-end">{{ row.balanceInCompanyCurrency | number: '1.2-2' }}</td>
              <td class="text-end">
                @if (editable() && !row.zeroBalance) {
                  <input type="number" class="form-control form-control-sm text-end ms-auto rate" min="0" step="any"
                         [attr.aria-label]="('::NewRate' | abpLocalization) + ' ' + row.accountName"
                         [value]="row.newExchangeRate" (change)="changeRate(row, $any($event.target).value)" />
                } @else {
                  {{ row.newExchangeRate | number: '1.4-6' }}
                }
              </td>
              <td class="text-end">{{ row.newBalanceInCompanyCurrency | number: '1.2-2' }}</td>
              <td class="text-end" [class.text-success]="(row.gainLoss ?? 0) > 0" [class.text-danger]="(row.gainLoss ?? 0) < 0">
                {{ row.gainLoss | number: '1.2-2' }}
              </td>
            </tr>
          }
        </tbody>
        <tfoot>
          <tr>
            <td colspan="7" class="text-end">{{ '::GainLossBooked' | abpLocalization }}</td>
            <td class="text-end">{{ sums().booked | number: '1.2-2' }}</td>
          </tr>
          <tr>
            <td colspan="7" class="text-end">{{ '::GainLossUnbooked' | abpLocalization }}</td>
            <td class="text-end">{{ sums().unbooked | number: '1.2-2' }}</td>
          </tr>
          <tr class="fw-bold">
            <td colspan="7" class="text-end">{{ '::TotalGainLoss' | abpLocalization }}</td>
            <td class="text-end" [class.text-success]="sums().total > 0" [class.text-danger]="sums().total < 0">
              {{ sums().total | number: '1.2-2' }}
            </td>
          </tr>
        </tfoot>
      </table>
    </div>
  `,
  styles: [`.rate { max-width: 8rem; }`],
})
export class RevaluationAccountsTableComponent {
  rows = input.required<RevaluationAccountDto[]>();
  companyCurrency = input('');
  editable = input(false);
  rateChanged = output<{ row: RevaluationAccountDto; rate: number }>();

  readonly key = rowKey;
  sums = computed(() => totals(this.rows()));

  changeRate(row: RevaluationAccountDto, value: string): void {
    this.rateChanged.emit({ row, rate: Number(value) });
  }
}
