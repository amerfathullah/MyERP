import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { BomExplorerComponent } from './bom-explorer.component';
import { ManufacturingService } from '../../proxy/controllers/manufacturing.service';

describe('BomExplorerComponent', () => {
  it('surfaces error toasts when loading BOM list or BOM tree fails', () => {
    const mfgMock = {
      getBomList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'BOM list failed' } } }))),
      getBom: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'BOM not found' } } }))),
    };
    const toasterMock = { error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ManufacturingService, useValue: mfgMock },
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: { get: () => 'bom-1' } } } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new BomExplorerComponent());
    comp.ngOnInit();

    expect(comp.loading()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('BOM list failed');
    expect(toasterMock.error).toHaveBeenCalledWith('BOM not found');
  });
});
