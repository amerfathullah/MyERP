import { Component, EventEmitter, Output, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { LocalizationPipe } from '@abp/ng.core';
import { formatLocalDate } from '../../utils/date-defaults.util';

export interface DateRange {
  from: string;
  to: string;
}

@Component({
  selector: 'app-date-presets',
  standalone: true,
  imports: [CommonModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="btn-group btn-group-sm">
      <button type="button" class="btn btn-outline-secondary" (click)="setThisMonth()">{{ '::ThisMonth' | abpLocalization }}</button>
      <button type="button" class="btn btn-outline-secondary" (click)="setLastMonth()">{{ '::LastMonth' | abpLocalization }}</button>
      <button type="button" class="btn btn-outline-secondary" (click)="setThisQuarter()">{{ '::ThisQuarter' | abpLocalization }}</button>
      <button type="button" class="btn btn-outline-secondary" (click)="clearDates()">
        <i class="fa fa-times"></i>
      </button>
    </div>
  `,
})
export class DatePresetsComponent {
  @Output() dateRange = new EventEmitter<DateRange>();

  setThisMonth(): void {
    const now = new Date();
    const from = new Date(now.getFullYear(), now.getMonth(), 1);
    const to = new Date(now.getFullYear(), now.getMonth() + 1, 0);
    this.emit(from, to);
  }

  setLastMonth(): void {
    const now = new Date();
    const from = new Date(now.getFullYear(), now.getMonth() - 1, 1);
    const to = new Date(now.getFullYear(), now.getMonth(), 0);
    this.emit(from, to);
  }

  setThisQuarter(): void {
    const now = new Date();
    const quarter = Math.floor(now.getMonth() / 3);
    const from = new Date(now.getFullYear(), quarter * 3, 1);
    const to = new Date(now.getFullYear(), quarter * 3 + 3, 0);
    this.emit(from, to);
  }

  clearDates(): void {
    this.dateRange.emit({ from: '', to: '' });
  }

  private emit(from: Date, to: Date): void {
    this.dateRange.emit({
      from: this.formatDate(from),
      to: this.formatDate(to),
    });
  }

  private formatDate(d: Date): string {
    return formatLocalDate(d);
  }
}
