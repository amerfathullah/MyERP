import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { LocalizationService } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { OpportunityDetailComponent } from './opportunity-detail.component';
import { OpportunityService } from '../../proxy/crm/opportunity.service';
import { CompetitorService } from '../../proxy/crm/competitor.service';
import { DocumentConversionService } from '../../proxy/sales/document-conversion.service';

describe('OpportunityDetailComponent Stages & Notes', () => {
  function createComponent(confirmStatus = Confirmation.Status.confirm) {
    const oppServiceMock = {
      get: vi.fn().mockReturnValue(of({ id: 'opp-1', title: 'Big Deal', status: 0 })),
      getNotes: vi.fn().mockReturnValue(of([{ id: 'n-1', noteText: 'Initial discovery', addedOn: '2026-11-16T08:00:00Z' }])),
      addNote: vi.fn().mockReturnValue(of({ id: 'n-2', noteText: 'Sent deck' })),
      editNote: vi.fn().mockReturnValue(of({ id: 'n-1', noteText: 'Updated note' })),
      deleteNote: vi.fn().mockReturnValue(of(void 0)),
      markReplied: vi.fn().mockReturnValue(of({ id: 'opp-1', status: 1 })),
      markQuotation: vi.fn().mockReturnValue(of({ id: 'opp-1', status: 2 })),
      close: vi.fn().mockReturnValue(of({ id: 'opp-1', status: 5 })),
      createCompetitor: vi.fn().mockReturnValue(of({})),
      deleteCompetitor: vi.fn().mockReturnValue(of(void 0)),
    };
    const conversionMock = {
      convertOpportunityToQuotation: vi.fn(),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(confirmStatus)) };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'opp-1' } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: OpportunityService, useValue: oppServiceMock },
        { provide: CompetitorService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: DocumentConversionService, useValue: conversionMock },
        { provide: ConfirmationService, useValue: confirmationMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new OpportunityDetailComponent());
    comp.ngOnInit();
    return { comp, oppServiceMock, conversionMock, toasterMock };
  }

  it('transitions opportunity through markReplied and markQuotation', () => {
    const { comp, oppServiceMock, toasterMock } = createComponent();

    comp.markReplied();
    expect(oppServiceMock.markReplied).toHaveBeenCalledWith('opp-1');
    expect(comp.opp()?.status).toBe(1);

    comp.markQuotation();
    expect(oppServiceMock.markQuotation).toHaveBeenCalledWith('opp-1');
    expect(comp.opp()?.status).toBe(2);
    expect(toasterMock.success).toHaveBeenCalledTimes(2);
  });

  it('supports adding, editing, and confirmed deleting of notes', () => {
    const { comp, oppServiceMock } = createComponent();
    expect(comp.notes()).toHaveLength(1);

    comp.newNoteText.set('  Sent deck  ');
    comp.addNote();
    expect(oppServiceMock.addNote).toHaveBeenCalledWith('opp-1', { noteText: 'Sent deck' });

    comp.startEditNote(comp.notes()[0]);
    comp.editingNoteText.set('Updated discovery');
    comp.saveEditNote('n-1');
    expect(oppServiceMock.editNote).toHaveBeenCalledWith('opp-1', 'n-1', { noteText: 'Updated discovery' });

    comp.deleteNote('n-1');
    expect(oppServiceMock.deleteNote).toHaveBeenCalledWith('opp-1', 'n-1');
  });

  it('requires confirmation before closing opportunity and surfaces competitor error toasts', () => {
    const { comp, oppServiceMock, toasterMock } = createComponent(Confirmation.Status.reject);
    comp.closeOpportunity();
    expect(oppServiceMock.close).not.toHaveBeenCalled();

    oppServiceMock.createCompetitor.mockReturnValueOnce(throwError(() => ({ error: { error: { message: 'Duplicate competitor' } } })));
    comp.selectedCompetitorId = 'comp-9';
    comp.addCompetitor();
    expect(toasterMock.error).toHaveBeenCalledWith('Duplicate competitor');
  });

  it('surfaces toaster error and clears isConverting when convertToQuotation fails', () => {
    const { comp, conversionMock, toasterMock } = createComponent();
    conversionMock.convertOpportunityToQuotation.mockReturnValueOnce(
      throwError(() => ({ error: { error: { message: 'Missing customer' } } }))
    );

    comp.convertToQuotation();

    expect(comp.isConverting()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Missing customer');
  });

  it('surfaces error toast and clears isLoading when ngOnInit get fails', () => {
    const { comp, oppServiceMock, toasterMock } = createComponent();
    oppServiceMock.get.mockReturnValueOnce(
      throwError(() => ({ error: { error: { message: 'Opportunity not found' } } }))
    );

    comp.ngOnInit();

    expect(comp.isLoading()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Opportunity not found');
  });

  it('surfaces error toast when loadNotes fails', () => {
    const { comp, oppServiceMock, toasterMock } = createComponent();
    oppServiceMock.getNotes.mockReturnValueOnce(
      throwError(() => ({ error: { error: { message: 'Notes load failed' } } }))
    );

    comp.loadNotes('opp-1');

    expect(toasterMock.error).toHaveBeenCalledWith('Notes load failed');
  });
});
