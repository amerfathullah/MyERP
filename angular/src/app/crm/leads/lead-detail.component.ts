import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { FormsModule } from '@angular/forms';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ConfirmationService, Confirmation, ToasterService } from '@abp/ng.theme.shared';
import type { Observable } from 'rxjs';
import { LeadService } from '../../proxy/crm/lead.service';
import { StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import type { CrmNoteDto, LeadDto } from '../../proxy/crm/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';

@Component({
  selector: 'app-lead-detail',
  standalone: true,
  imports: [BreadcrumbComponent, ActivityLogComponent, DocumentConnectionsComponent, CommonModule, RouterModule, FormsModule, PageModule, LocalizationPipe, StatusBadgeComponent],
  templateUrl: './lead-detail.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./lead-detail.component.scss'],
})
export class LeadDetailComponent implements OnInit {
  private route = inject(ActivatedRoute);
  private router = inject(Router);
  private service = inject(LeadService);
  private confirmation = inject(ConfirmationService);
  private toaster = inject(ToasterService);

  lead: LeadDto | null = null;
  notes = signal<CrmNoteDto[]>([]);
  newNoteText = '';
  editingNoteId = signal<string | null>(null);
  editingNoteText = signal('');

  ngOnInit(): void {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.service.get(id).subscribe({
      next: (result) => {
        this.lead = result;
      },
      error: (err: { error?: { error?: { message?: string } } }) =>
        this.toaster.error(extractAbpErrorMessage(err, '::LoadFailed')),
    });
    this.loadNotes();
  }

  loadNotes(): void {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.service.getNotes(id).subscribe({
      next: (r) => this.notes.set(r ?? []),
      error: (err: { error?: { error?: { message?: string } } }) =>
        this.toaster.error(extractAbpErrorMessage(err, '::LoadFailed')),
    });
  }

  addNote(): void {
    if (!this.newNoteText.trim()) return;
    const id = this.lead?.id ?? this.route.snapshot.paramMap.get('id')!;
    this.service.addNote(id, { noteText: this.newNoteText }).subscribe({
      next: () => { this.newNoteText = ''; this.loadNotes(); },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  startEditNote(note: CrmNoteDto): void {
    if (!note.id) return;
    this.editingNoteId.set(note.id);
    this.editingNoteText.set(note.noteText ?? '');
  }

  cancelEditNote(): void {
    this.editingNoteId.set(null);
    this.editingNoteText.set('');
  }

  saveEditNote(noteId: string): void {
    const text = this.editingNoteText().trim();
    if (!text) return;
    const id = this.lead?.id ?? this.route.snapshot.paramMap.get('id')!;
    this.service.editNote(id, noteId, { noteText: text }).subscribe({
      next: () => {
        this.editingNoteId.set(null);
        this.editingNoteText.set('');
        this.loadNotes();
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  deleteNote(noteId: string): void {
    const id = this.lead?.id ?? this.route.snapshot.paramMap.get('id')!;
    this.confirmation.warn('::DeleteConfirmation', '::AreYouSure').subscribe((status) => {
      if (status !== Confirmation.Status.confirm) return;
      this.service.deleteNote(id, noteId).subscribe({
        next: () => {
          this.toaster.success('::SuccessfullyDeleted');
          this.loadNotes();
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    });
  }

  qualify(): void {
    this.runAction(this.service.qualify(this.lead!.id!), '::SuccessfullyQualified', '::QualifyFailed');
  }

  markLost(): void {
    this.confirmation.warn('::CRM:MarkLeadLostConfirmation', '::AreYouSure').subscribe((status) => {
      if (status === Confirmation.Status.confirm) {
        this.runAction(this.service.markLost(this.lead!.id!), '::MarkedLost', '::OperationFailed');
      }
    });
  }

  convertToOpportunity(): void {
    this.service.convertToOpportunity({
      leadId: this.lead!.id!,
      title: `${this.lead!.fullName ?? this.lead!.firstName} - Opportunity`,
      opportunityAmount: 0,
    }).subscribe({
      next: (opp) => {
        this.toaster.success('::SuccessfullyConverted');
        this.router.navigate(['/crm/opportunities', opp.id]);
      },
      error: (err) => {
        this.toaster.error(extractAbpErrorMessage(err, '::ConversionFailed'));
      },
    });
  }

  createProspect(): void {
    this.service.createProspectAndContact(this.lead!.id!, {
      createContact: true,
      createProspect: true,
    }).subscribe({
      next: (result) => {
        this.toaster.success('::SuccessfullyCreated');
        if (result.prospectId) {
          this.router.navigate(['/crm/prospects', result.prospectId]);
        }
      },
      error: (err: any) => {
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  convertToCustomer(): void {
    this.service.convertToCustomer({ leadId: this.lead!.id! }).subscribe({
      next: (customerId) => {
        this.toaster.success('::SuccessfullyConverted');
        // responseType:'text' on this endpoint returns the raw JSON-quoted string, not a parsed value
        this.router.navigate(['/customers', customerId.replace(/^"|"$/g, ''), 'edit']);
      },
      error: (err: any) => {
        this.toaster.error(extractAbpErrorMessage(err, '::ConversionFailed'));
      },
    });
  }

  delete(): void {
    this.confirmation.warn('::DeleteConfirmationMessage', '::AreYouSure').subscribe((status) => {
      if (status === Confirmation.Status.confirm) {
        this.service.delete(this.lead!.id!).subscribe({
          next: () => {
            this.toaster.success('::SuccessfullyDeleted');
            this.router.navigate(['/crm/leads']);
          },
          error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::DeleteFailed')),
        });
      }
    });
  }

  /** Reloads only once the action is done, so the page never shows the status from before it. */
  private runAction(request: Observable<unknown>, done: string, failed: string): void {
    request.subscribe({
      next: () => {
        this.toaster.success(done);
        this.reloadAfterAction();
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, failed)),
    });
  }

  private reloadAfterAction(): void {
    this.service.get(this.lead!.id!).subscribe({
      next: (result) => { this.lead = result; },
      error: (err: { error?: { error?: { message?: string } } }) =>
        this.toaster.error(extractAbpErrorMessage(err, '::LoadFailed')),
    });
  }

  getStatusLabel(): string {
    const map: Record<number, string> = { 0: 'New', 1: 'Open', 2: 'Replied', 3: 'Interested', 4: 'Qualified', 5: 'Converted', 6: 'Lost', 7: 'DoNotContact' };
    return map[this.lead?.status ?? 0] ?? 'New';
  }

  getSourceLabel(): string {
    const map: Record<number, string> = { 0: 'Website', 1: 'Referral', 2: 'Campaign', 3: 'Cold Call', 4: 'Advertisement', 5: 'Social Media', 6: 'Trade Show', 7: 'Partner', 8: 'Other' };
    return map[this.lead?.source ?? 0] ?? 'Other';
  }
}
