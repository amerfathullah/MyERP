import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { RouterModule } from '@angular/router';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { AutomationRuleStore } from '../store/automation-rule.store';
import { AutomationRuleService } from '../../proxy/automation/automation-rule.service';
import type { AutomationExecutionLogDto, AutomationRuleDto } from '../../proxy/automation/dtos/models';
import { PaginationComponent, type PageEvent } from '../../shared/components/pagination/pagination.component';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-automation-rule-list',
  standalone: true,
  imports: [
    CommonModule, PageModule, LocalizationPipe, RouterModule, PaginationComponent],
  templateUrl: './automation-rule-list.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./automation-rule-list.component.scss'],
})
export class AutomationRuleListComponent implements OnInit {
  readonly store = inject(AutomationRuleStore);
  private ruleService = inject(AutomationRuleService);
  private confirmation = inject(ConfirmationService);
  private toaster = inject(ToasterService);

  selectedRule = signal<AutomationRuleDto | null>(null);
  executionLogs = signal<AutomationExecutionLogDto[]>([]);
  isLoadingLogs = signal(false);
  readonly triggerLabels: Record<number, string> = {
    0: '::DocumentSubmitted',
    1: '::DocumentApproved',
    2: '::DocumentPosted',
    3: '::DocumentCancelled',
    4: '::PaymentReceived',
    5: '::StockBelowReorder',
    6: '::InvoiceOverdue',
    7: '::EInvoiceValidated',
    8: '::EInvoiceRejected',
    9: '::ApprovalRequired',
    100: '::DailySchedule',
    101: '::WeeklySchedule',
    102: '::MonthlySchedule',
  };

  pageSize = 10;
  currentPage = 0;

  readonly actionLabels: Record<number, string> = {
    0: '::SendNotification',
    1: '::SendEmail',
    2: '::SubmitToLhdn',
    3: '::CreateApprovalRequest',
    4: '::UpdateField',
    5: '::CreateFollowUpTask',
    6: '::PostToAccounting',
  };

  ngOnInit(): void {
    this.store.load({ skipCount: 0, maxResultCount: this.pageSize, sorting: '' });
  }

  onPageChange(event: PageEvent): void {
    this.currentPage = event.pageIndex;
    this.store.load({
      skipCount: event.pageIndex * this.pageSize,
      maxResultCount: this.pageSize,
      sorting: '',
    });
  }

  toggleActive(id: string): void {
    this.store.toggleActive(id);
  }

  viewExecutionLogs(rule: AutomationRuleDto): void {
    if (!rule.id) return;
    if (this.selectedRule()?.id === rule.id) {
      this.closeExecutionLogs();
      return;
    }
    this.selectedRule.set(rule);
    this.isLoadingLogs.set(true);
    this.ruleService.getExecutionLogs(rule.id, { skipCount: 0, maxResultCount: 20, sorting: '' }).subscribe({
      next: (res) => {
        this.executionLogs.set(res.items ?? []);
        this.isLoadingLogs.set(false);
      },
      error: (err: any) => {
        this.executionLogs.set([]);
        this.isLoadingLogs.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  closeExecutionLogs(): void {
    this.selectedRule.set(null);
    this.executionLogs.set([]);
  }

  delete(id: string): void {
    this.confirmation.warn('::DeleteConfirmation', '::AreYouSure').subscribe((status) => {
      if (status === Confirmation.Status.confirm) {
        this.store.remove(id);
      }
    });
  }
}
