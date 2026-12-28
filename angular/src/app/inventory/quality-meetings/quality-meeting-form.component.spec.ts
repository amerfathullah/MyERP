import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { QualityMeetingFormComponent } from './quality-meeting-form.component';
import { QualityManagementService } from '../../proxy/inventory/quality-management.service';
import { QualityMeetingStatus } from '../../proxy/inventory/quality-meeting-status.enum';

describe('QualityMeetingFormComponent', () => {
  it('updates open meeting agendas/minutes and supports reopenMeeting', () => {
    const router = { navigate: vi.fn() };
    const toaster = { error: vi.fn(), success: vi.fn() };
    const service = {
      getMeeting: vi.fn().mockReturnValue(of({
        id: 'mtg-1',
        companyId: 'co-1',
        meetingDate: '2026-04-15T00:00:00Z',
        chairperson: 'QA Lead',
        attendees: 'Team',
        status: QualityMeetingStatus.Open,
        agendas: [{ id: 'a1', agenda: 'ISO Review' }],
        minutes: [{ id: 'm1', discussion: 'Checked CAPA', actionPlan: 'Close' }],
      })),
      updateMeeting: vi.fn().mockReturnValue(of({})),
      reopenMeeting: vi.fn().mockReturnValue(of({})),
    };

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: QualityManagementService, useValue: service },
        { provide: ToasterService, useValue: toaster },
        { provide: Router, useValue: router },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'mtg-1' } } } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new QualityMeetingFormComponent());
    comp.ngOnInit();

    expect(comp.agendasArray.length).toBe(1);
    comp.addAgenda('Defect Pareto');
    comp.save();

    expect(service.updateMeeting).toHaveBeenCalledWith('mtg-1', expect.objectContaining({
      agendas: ['ISO Review', 'Defect Pareto'],
    }));

    comp.reopenMeeting();
    expect(service.reopenMeeting).toHaveBeenCalledWith('mtg-1');
  });
});
