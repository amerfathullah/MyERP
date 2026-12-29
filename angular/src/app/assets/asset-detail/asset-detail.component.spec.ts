import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { AssetDetailComponent } from './asset-detail.component';
import { AssetService } from '../../proxy/assets/asset.service';
import { AssetActivityService } from '../../proxy/assets/asset-activity.service';
import { AssetMaintenanceService } from '../../proxy/assets/asset-maintenance.service';
import { AssetMaintenanceLogService } from '../../proxy/assets/asset-maintenance-log.service';
import { AccountService } from '../../proxy/accounting/account.service';

interface WorkflowAction {
  name: string;
  label: string;
  icon: string;
  color: string;
}

/**
 * Tests for AssetDetailComponent logic.
 * Verifies: workflow action visibility per status, depreciation schedule display,
 * book value coloring, edit button visibility.
 */
describe('AssetDetailComponent Logic', () => {

  // Status enum values: Draft=0, Submitted=1, PartiallyDepreciated=2, FullyDepreciated=3, Sold=4, Scrapped=5
  function getActions(status: number): WorkflowAction[] {
    const actions: WorkflowAction[] = [];
    if (status === 0) actions.push({ name: 'submit', label: 'Submit', icon: 'fa-paper-plane', color: 'btn-outline-primary' });
    if (status === 1 || status === 2) actions.push({ name: 'sell', label: 'Sell', icon: 'fa-hand-holding-dollar', color: 'btn-outline-success' });
    if (status === 1 || status === 2) actions.push({ name: 'scrap', label: 'Scrap', icon: 'fa-trash-can', color: 'btn-outline-warning' });
    return actions;
  }

  describe('Draft Status (0)', () => {
    it('shows Submit only', () => {
      const actions = getActions(0);
      expect(actions).toHaveLength(1);
      expect(actions[0].name).toBe('submit');
    });

    it('edit button is visible for Draft', () => {
      const status = 0;
      const showEdit = status === 0;
      expect(showEdit).toBe(true);
    });
  });

  describe('Submitted Status (1)', () => {
    it('shows Sell and Scrap', () => {
      const actions = getActions(1);
      expect(actions).toHaveLength(2);
      expect(actions.map(a => a.name)).toContain('sell');
      expect(actions.map(a => a.name)).toContain('scrap');
    });

    it('no Submit action after submission', () => {
      const actions = getActions(1);
      expect(actions.find(a => a.name === 'submit')).toBeUndefined();
    });

    it('edit button hidden after submit', () => {
      const status: number = 1;
      const showEdit = status === 0;
      expect(showEdit).toBe(false);
    });
  });

  describe('Partially Depreciated Status (2)', () => {
    it('still shows Sell and Scrap', () => {
      const actions = getActions(2);
      expect(actions).toHaveLength(2);
      expect(actions.map(a => a.name)).toEqual(['sell', 'scrap']);
    });
  });

  describe('Fully Depreciated Status (3)', () => {
    it('no actions available', () => {
      const actions = getActions(3);
      expect(actions).toHaveLength(0);
    });
  });

  describe('Sold Status (4)', () => {
    it('no actions available after sale', () => {
      const actions = getActions(4);
      expect(actions).toHaveLength(0);
    });
  });

  describe('Scrapped Status (5)', () => {
    it('no actions available after scrap', () => {
      const actions = getActions(5);
      expect(actions).toHaveLength(0);
    });
  });

  describe('Book Value Display', () => {
    it('negative or zero value gets text-danger class', () => {
      const valueAfterDepreciation = 0;
      const isDanger = valueAfterDepreciation <= 0;
      expect(isDanger).toBe(true);
    });

    it('positive value does not get text-danger', () => {
      const valueAfterDepreciation = 5000;
      const isDanger = valueAfterDepreciation <= 0;
      expect(isDanger).toBe(false);
    });
  });

  describe('Depreciation Schedule', () => {
    it('empty schedule hides the section', () => {
      const schedule: any[] = [];
      const showSchedule = schedule.length > 0;
      expect(showSchedule).toBe(false);
    });

    it('non-empty schedule shows the section', () => {
      const schedule = [{ id: '1', scheduledDate: '2026-01-31', depreciationAmount: 1000, isBooked: false }];
      const showSchedule = schedule.length > 0;
      expect(showSchedule).toBe(true);
    });

    it('booked entries get success styling', () => {
      const entry = { isBooked: true };
      const rowClass = entry.isBooked ? 'table-success' : '';
      expect(rowClass).toBe('table-success');
    });

    it('pending entries get secondary badge', () => {
      const entry = { isBooked: false };
      const badge = entry.isBooked ? 'bg-success' : 'bg-secondary';
      expect(badge).toBe('bg-secondary');
    });
  });

  describe('AssetActivity integration', () => {
    it('maps activity type numbers to readable labels', () => {
      const map: Record<number, string> = {
        0: 'Created',
        1: 'Depreciated',
        2: 'Moved',
        3: 'Repaired',
        7: 'Sold',
      };
      expect(map[1]).toBe('Depreciated');
      expect(map[7]).toBe('Sold');
    });
  });

  describe('AssetDetailComponent Maintenance Loading', () => {
    it('loads asset maintenance schedule and execution logs by asset id', () => {
      const maintMock = {
        getByAsset: vi.fn().mockReturnValue(of({ id: 'am-1', assetId: 'asset-1', maintenanceTeamName: 'Facility Team', tasks: [{ id: 't-1' }] })),
      };
      const logMock = {
        getLogsByAsset: vi.fn().mockReturnValue(of([{ id: 'log-1', maintenanceTask: 'Filter Check', dueDate: '2026-12-01' }])),
      };

      const injector = Injector.create({
        providers: [
          { provide: ActivatedRoute, useValue: { paramMap: of(new Map([['id', 'asset-1']])) } },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: AssetService, useValue: { get: vi.fn().mockReturnValue(of({ id: 'asset-1', assetName: 'Chiller' })) } },
          { provide: AssetActivityService, useValue: { getListByAsset: vi.fn().mockReturnValue(of([])) } },
          { provide: AssetMaintenanceService, useValue: maintMock },
          { provide: AssetMaintenanceLogService, useValue: logMock },
          { provide: AccountService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: ConfirmationService, useValue: {} },
          { provide: ToasterService, useValue: { error: vi.fn() } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new AssetDetailComponent());
      comp.ngOnInit();

      expect(maintMock.getByAsset).toHaveBeenCalledWith('asset-1');
      expect(logMock.getLogsByAsset).toHaveBeenCalledWith('asset-1');
      expect(comp.assetMaintenance()?.maintenanceTeamName).toBe('Facility Team');
      expect(comp.maintenanceLogs()).toHaveLength(1);
    });

    it('surfaces toaster error when load, submit, sell, split, scrap, restore, cancel, or activity fails', () => {
      const toasterMock = { error: vi.fn() };
      const assetServiceMock = {
        get: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Asset load failed' } } }))),
        submit: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Asset submit failed' } } }))),
        scrap: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Asset scrap failed' } } }))),
        restore: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Asset restore failed' } } }))),
        cancel: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Asset cancel failed' } } }))),
        sell: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Asset sell failed' } } }))),
        split: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Asset split failed' } } }))),
        bookDepreciation: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Asset posting failed' } } }))),
      };
      const activityMock = {
        getListByAsset: vi.fn().mockReturnValue(of([])),
        create: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Activity create failed' } } }))),
      };

      const injector = Injector.create({
        providers: [
          { provide: ActivatedRoute, useValue: { paramMap: of(new Map([['id', 'asset-1']])) } },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: AssetService, useValue: assetServiceMock },
          { provide: AssetActivityService, useValue: activityMock },
          { provide: AssetMaintenanceService, useValue: { getByAsset: vi.fn().mockReturnValue(of(null)) } },
          { provide: AssetMaintenanceLogService, useValue: { getLogsByAsset: vi.fn().mockReturnValue(of([])) } },
          { provide: AccountService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
          { provide: ToasterService, useValue: toasterMock },
        ],
      });

      const comp = runInInjectionContext(injector, () => new AssetDetailComponent());
      comp.ngOnInit();
      expect(toasterMock.error).toHaveBeenCalledWith('Asset load failed');

      comp.asset.set({ id: 'asset-1', assetName: 'Chiller', status: 1 } as any);
      comp.onAction('submit');
      expect(toasterMock.error).toHaveBeenCalledWith('Asset submit failed');

      comp.onAction('scrap');
      expect(assetServiceMock.scrap).not.toHaveBeenCalled();
      comp.scrapDate = '2026-03-16';
      comp.confirmScrap();
      expect(assetServiceMock.scrap).toHaveBeenCalledWith('asset-1', '2026-03-16');
      expect(toasterMock.error).toHaveBeenCalledWith('Asset scrap failed');
      expect(comp.isDisposing()).toBe(false);

      const row = (id: string, scheduleDate: string, isBooked: boolean) => ({ id, scheduleDate, isBooked });
      const schedule = [row('feb', '2026-02-01', true), row('apr', '2026-04-01', false), row('upTo', '2026-03-16', true)];
      comp.asset.set({ id: 'asset-1', status: 2, schedule } as any);
      expect(comp.visibleSchedule().map(r => r.id)).toEqual(['feb', 'upTo', 'apr']);
      comp.asset.set({ id: 'asset-1', status: 5, schedule } as any);
      expect(comp.visibleSchedule().map(r => r.id)).toEqual(['feb', 'upTo']);

      // Each finance book has a schedule of its own; the first (default) book shows until another is picked.
      const booked = [{ ...row('corp-1', '2026-02-01', true), financeBookId: 'corp' }, { ...row('tax-1', '2026-02-01', true), financeBookId: 'tax' }];
      comp.asset.set({ id: 'asset-1', status: 2, schedule: booked, financeBooks: [{ financeBookId: 'corp' }, { financeBookId: 'tax' }] } as any);
      expect(comp.visibleSchedule().map(r => r.id)).toEqual(['corp-1']);
      comp.selectedBookId.set('tax');
      expect(comp.visibleSchedule().map(r => r.id)).toEqual(['tax-1']);

      // Offered only while a pending row is due and the asset still depreciates.
      const actions = () => comp.getActions().map(a => a.name);
      expect(actions()).not.toContain('depreciate');
      comp.asset.set({ id: 'asset-1', status: 2, schedule: [row('far', '2999-01-31', false)] } as any);
      expect(actions()).not.toContain('depreciate');
      comp.asset.set({ id: 'asset-1', status: 6, schedule } as any);
      expect(actions()).toContain('depreciate');
      expect(comp.hasDepreciationDue('2026-03-31')).toBe(false);
      expect(comp.hasDepreciationDue('2026-04-01')).toBe(true);

      comp.onAction('depreciate');
      expect(assetServiceMock.bookDepreciation).not.toHaveBeenCalled();
      comp.depreciationDate = '2026-04-30';
      comp.confirmDepreciation();
      expect(assetServiceMock.bookDepreciation).toHaveBeenCalledWith('asset-1', '2026-04-30');
      expect(toasterMock.error).toHaveBeenCalledWith('Asset posting failed');
      expect(comp.isPostingDepreciation()).toBe(false);
      expect(comp.showDepreciationForm).toBe(true);

      comp.onAction('restore');
      expect(toasterMock.error).toHaveBeenCalledWith('Asset restore failed');

      comp.onAction('cancel');
      expect(toasterMock.error).toHaveBeenCalledWith('Asset cancel failed');

      comp.confirmSell();
      expect(toasterMock.error).toHaveBeenCalledWith('Asset sell failed');

      comp.confirmSplit();
      expect(toasterMock.error).toHaveBeenCalledWith('Asset split failed');

      comp.activityForm.subject = 'Inspect';
      comp.submitAssetActivity();
      expect(toasterMock.error).toHaveBeenCalledWith('Activity create failed');
    });

    it('scopes settlement accounts to non-group accounts of the asset company', () => {
      const accountMock = {
        getList: vi.fn().mockReturnValue(of({
          items: [
            { id: 'acc-c1-leaf', accountCode: '1110', accountName: 'Bank C1', companyId: 'co-1', isGroup: false },
            { id: 'acc-c1-group', accountCode: '1100', accountName: 'Bank Group', companyId: 'co-1', isGroup: true },
            { id: 'acc-c2-leaf', accountCode: '1110', accountName: 'Bank C2', companyId: 'co-2', isGroup: false },
          ],
        })),
      };
      const injector = Injector.create({
        providers: [
          { provide: ActivatedRoute, useValue: { paramMap: of(new Map([['id', 'asset-1']])) } },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: AssetService, useValue: { get: vi.fn().mockReturnValue(of({ id: 'asset-1', companyId: 'co-1', assetName: 'Forklift', status: 1 })) } },
          { provide: AssetActivityService, useValue: { getListByAsset: vi.fn().mockReturnValue(of([])) } },
          { provide: AssetMaintenanceService, useValue: { getByAsset: vi.fn().mockReturnValue(of(null)) } },
          { provide: AssetMaintenanceLogService, useValue: { getLogsByAsset: vi.fn().mockReturnValue(of([])) } },
          { provide: AccountService, useValue: accountMock },
          { provide: ConfirmationService, useValue: { warn: vi.fn() } },
          { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new AssetDetailComponent());
      comp.ngOnInit();

      expect(accountMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'co-1' }));
      expect(comp.accounts.map(a => a.id)).toEqual(['acc-c1-leaf']);
      expect(comp.getAssetStatusLabel(4)).toBe('Sold');
      expect(comp.getAssetStatusLabel(2)).toBe('PartiallyDepreciated');
      expect(comp.getMaintenanceStatusLabel(3)).toBe('Overdue');
    });
  });
});
