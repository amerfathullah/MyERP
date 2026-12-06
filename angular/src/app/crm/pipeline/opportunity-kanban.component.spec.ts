import { Injector, runInInjectionContext, signal } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { OpportunityKanbanComponent } from './opportunity-kanban.component';
import { OpportunityService } from '../../proxy/crm/opportunity.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('OpportunityKanbanComponent', () => {
  it('converts FX opportunity amounts, ignores closed statuses for overdue, and shows load error toast', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const oppService = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          {
            id: 'opp-usd',
            title: 'USD Deal',
            salesStage: 'Proposal',
            opportunityAmount: 1000,
            conversionRate: 4.5,
            probability: 50,
            status: 3, // Converted
            expectedClosingDate: '2020-01-01',
            creationTime: '2026-01-01',
          },
        ],
      })),
      updateStage: vi.fn().mockReturnValue(of({})),
    };

    const injector = Injector.create({
      providers: [
        { provide: OpportunityService, useValue: oppService },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-1') } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new OpportunityKanbanComponent());
    comp.loadOpportunities();

    const proposal = comp.columns().find(c => c.stage === 'Proposal')!;
    expect(proposal.totalAmount).toBe(4500);
    expect(proposal.cards[0].isOverdue).toBe(false);

    oppService.getList.mockReturnValueOnce(throwError(() => ({ error: { error: { message: 'Kanban load failed' } } })));
    comp.loadOpportunities();

    expect(comp.loading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Kanban load failed');
  });
});
