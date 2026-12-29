import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { PageModule } from '@abp/ng.components/page';
import { ActivatedRoute, RouterModule } from '@angular/router';
import { DocumentWorkflowComponent, WorkflowAction } from '../../shared/components/document-workflow/document-workflow.component';
import { LoadingOverlayComponent } from '../../shared/components/loading-overlay/loading-overlay.component';
import { PayrollService } from '../../proxy/human-resources/payroll.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import type { PayrollEntryDto } from '../../proxy/human-resources/models';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';

import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';
import { LocalizationPipe } from '@abp/ng.core';

@Component({
  selector: 'app-payroll-detail',
  standalone: true,
  imports: [
    BreadcrumbComponent, CommonModule, FormsModule, RouterModule, PageModule,
    DocumentWorkflowComponent, LoadingOverlayComponent, ActivityLogComponent, DocumentConnectionsComponent, LocalizationPipe],
  templateUrl: './payroll-detail.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./payroll-detail.component.scss'],
})
export class PayrollDetailComponent implements OnInit {
  private route = inject(ActivatedRoute);
  private service = inject(PayrollService);
  private accountService = inject(AccountService);
  private companyContext = inject(CompanyContextService, { optional: true });
  private toaster = inject(ToasterService);
  private confirmation = inject(ConfirmationService);

  entry: PayrollEntryDto | null = null;

  // Bank Entry dialog state
  showBankEntryDialog = false;
  isCreatingBankEntry = false;
  bankAccountId = '';
  paymentDate = todayLocalDate();
  paymentReference = '';
  bankAccounts = signal<any[]>([]);
  private allBankAccounts: any[] = [];
  bankEntryResult: { journalEntryId: string; journalEntryNumber: string; totalAmount: number } | null = null;

  get workflowActions(): WorkflowAction[] {
    if (!this.entry) return [];
    const actions: WorkflowAction[] = [];
    if (this.entry.status === 'Draft') {
      actions.push({ name: 'submit', label: '::Submit', icon: 'paper-plane', color: 'primary' });
    }
    if (this.entry.status === 'Submitted') {
      actions.push({ name: 'cancel', label: '::Cancel', icon: 'ban', color: 'danger' });
    }
    return actions;
  }

  ngOnInit(): void {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.service.get(id).subscribe({
      next: r => {
        this.entry = r;
        this.loadBankAccounts(r.companyId || this.companyContext?.currentCompanyId?.() || undefined);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  private loadBankAccounts(companyId: string | undefined): void {
    this.accountService.getList({ companyId, skipCount: 0, maxResultCount: 500, sorting: '' } as any)
      .subscribe({
        next: res => {
          this.allBankAccounts = (res.items ?? []).filter((a: any) =>
            !a.isGroup && (a.accountSubType === 12 || a.accountSubType === 13)); // BankAccount=12, CashAccount=13
          this.refreshBankAccounts();
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
  }

  private refreshBankAccounts(): void {
    const cid = (this.entry as any)?.companyId || '';
    this.bankAccounts.set(
      this.allBankAccounts.filter((a: any) => !cid || !a.companyId || a.companyId === cid)
    );
  }

  onWorkflowAction(action: string): void {
    const id = this.entry!.id!;
    const reload = () => this.service.get(id).subscribe({
      next: (r) => { this.entry = r; },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
    if (action === 'submit') {
      this.service.submit(id).subscribe({
        next: () => reload(),
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    } else if (action === 'cancel') {
      this.confirmation.warn('::CancelConfirmation', '::AreYouSure').subscribe((status) => {
        if (status !== Confirmation.Status.confirm) return;
        this.service.cancel(id).subscribe({
          next: () => {
            this.bankEntryResult = null;
            this.showBankEntryDialog = false;
            reload();
          },
          error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
        });
      });
    }
  }

  createBankEntry(): void {
    if (!this.bankAccountId || !this.entry) return;
    this.isCreatingBankEntry = true;

    this.service.createBankEntry({
      payrollEntryId: this.entry.id!,
      bankAccountId: this.bankAccountId,
      referenceNumber: this.paymentReference || undefined,
      paymentDate: this.paymentDate || undefined,
    } as any).subscribe({
      next: (result: any) => {
        this.bankEntryResult = result;
        this.showBankEntryDialog = false;
        this.isCreatingBankEntry = false;
        this.toaster.success('::BankEntryCreated');
      },
      error: (err: any) => {
        this.isCreatingBankEntry = false;
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }
}
