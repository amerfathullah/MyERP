import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { ReactiveFormsModule, FormBuilder, Validators } from '@angular/forms';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { AutomationRuleService } from '../../proxy/automation/automation-rule.service';
import type { CreateAutomationRuleDto, UpdateAutomationRuleDto } from '../../proxy/automation/dtos/models';
import { AutoValidationDirective } from '../../shared/directives/auto-validation.directive';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-automation-rule-form',
  standalone: true,
  imports: [
    AutoValidationDirective, CommonModule, PageModule, LocalizationPipe, ReactiveFormsModule, RouterLink],
  templateUrl: './automation-rule-form.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./automation-rule-form.component.scss'],
})
export class AutomationRuleFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private route = inject(ActivatedRoute);
  private router = inject(Router);
  private service = inject(AutomationRuleService);
  private toaster = inject(ToasterService);

  ruleId = signal<string | null>(null);
  isEditMode = signal(false);
  saving = signal(false);

  form = this.fb.group({
    name: ['', [Validators.required, Validators.maxLength(128)]],
    description: [''],
    trigger: [0, Validators.required],
    documentType: [''],
    conditionExpression: [''],
    action: [0, Validators.required],
    actionConfig: [''],
    isActive: [true],
    priority: [0],
  });

  triggers = [
    { value: 0, labelKey: '::DocumentSubmitted' },
    { value: 1, labelKey: '::DocumentApproved' },
    { value: 2, labelKey: '::DocumentPosted' },
    { value: 3, labelKey: '::DocumentCancelled' },
    { value: 4, labelKey: '::PaymentReceived' },
    { value: 5, labelKey: '::StockBelowReorder' },
    { value: 6, labelKey: '::InvoiceOverdue' },
    { value: 7, labelKey: '::EInvoiceValidated' },
    { value: 8, labelKey: '::EInvoiceRejected' },
    { value: 9, labelKey: '::ApprovalRequired' },
    { value: 100, labelKey: '::DailySchedule' },
    { value: 101, labelKey: '::WeeklySchedule' },
    { value: 102, labelKey: '::MonthlySchedule' },
  ];

  actions = [
    { value: 0, labelKey: '::SendNotification' },
    { value: 1, labelKey: '::SendEmail' },
    { value: 2, labelKey: '::SubmitToLhdn' },
    { value: 3, labelKey: '::CreateApprovalRequest' },
    { value: 4, labelKey: '::UpdateField' },
    { value: 5, labelKey: '::CreateFollowUpTask' },
    { value: 6, labelKey: '::PostToAccounting' },
  ];

  documentTypes = [
    { value: 'SalesInvoice', labelKey: '::SalesInvoice' },
    { value: 'PurchaseInvoice', labelKey: '::PurchaseInvoice' },
    { value: 'Quotation', labelKey: '::Quotation' },
    { value: 'SalesOrder', labelKey: '::SalesOrder' },
    { value: 'DeliveryNote', labelKey: '::DeliveryNote' },
    { value: 'PaymentEntry', labelKey: '::PaymentEntry' },
    { value: 'JournalEntry', labelKey: '::JournalEntry' },
    { value: 'StockEntry', labelKey: '::StockEntry' },
  ];

  ngOnInit(): void {
    const id = this.route.snapshot.paramMap.get('id');
    if (id) {
      this.ruleId.set(id);
      this.isEditMode.set(true);
      this.service.get(id).subscribe({
        next: (rule) => {
          this.form.patchValue({
            name: rule.name ?? '',
            description: rule.description ?? '',
            trigger: rule.trigger ?? 0,
            documentType: rule.documentType ?? '',
            conditionExpression: rule.conditionExpression ?? '',
            action: rule.action ?? 0,
            actionConfig: rule.actionConfig ?? '',
            isActive: rule.isActive ?? true,
            priority: rule.priority ?? 0,
          });
          this.form.get('trigger')?.disable();
          this.form.get('documentType')?.disable();
          this.form.markAsPristine();
        },
        error: (err) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadRecord')),
      });
    }
  }

  save(): void {
    if (this.form.invalid || this.saving()) {
      this.form.markAllAsTouched();
      return;
    }

    this.saving.set(true);
    const value = this.form.getRawValue();
    const id = this.ruleId();

    const request$ = id
      ? this.service.update(id, {
          name: value.name!,
          description: value.description || undefined,
          conditionExpression: value.conditionExpression || undefined,
          action: value.action!,
          actionConfig: value.actionConfig || undefined,
          isActive: value.isActive ?? true,
          priority: Number(value.priority ?? 0),
        } as UpdateAutomationRuleDto)
      : this.service.create({
          name: value.name!,
          description: value.description || undefined,
          trigger: value.trigger!,
          documentType: value.documentType || undefined,
          conditionExpression: value.conditionExpression || undefined,
          action: value.action!,
          actionConfig: value.actionConfig || undefined,
          isActive: value.isActive ?? true,
          priority: Number(value.priority ?? 0),
        } as CreateAutomationRuleDto);

    request$.subscribe({
      next: () => {
        this.saving.set(false);
        this.form.markAsPristine();
        this.router.navigate(['/automation']);
      },
      error: (err) => {
        this.saving.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::FailedToSaveAutomationRule'));
      },
    });
  }

  hasUnsavedChanges(): boolean { return this.form.dirty; }
}