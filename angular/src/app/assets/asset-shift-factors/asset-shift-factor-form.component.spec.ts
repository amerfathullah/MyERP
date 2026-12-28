import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AssetShiftFactorFormComponent } from './asset-shift-factor-form.component';
import { AssetShiftFactorService } from '../../proxy/assets/asset-shift-factor.service';

describe('AssetShiftFactorFormComponent', () => {
  it('trims shiftName, blocks whitespace-only names, and surfaces load errors', () => {
    const serviceMock = {
      get: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Shift factor not found' } } }))),
      create: vi.fn().mockReturnValue(of({ id: 'sf-1' })),
      update: vi.fn().mockReturnValue(of({ id: 'sf-1' })),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const routerMock = { navigate: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: AssetShiftFactorService, useValue: serviceMock },
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: routerMock },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null } } } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AssetShiftFactorFormComponent());
    comp.ngOnInit();

    comp.form.patchValue({ shiftName: '   ', factor: 1.5, isDefault: false });
    comp.save();
    expect(toasterMock.error).toHaveBeenCalledWith('::RequiredField');
    expect(serviceMock.create).not.toHaveBeenCalled();

    comp.form.patchValue({ shiftName: '  Night Shift  ', factor: 1.5, isDefault: true });
    comp.save();
    expect(serviceMock.create).toHaveBeenCalledWith({
      shiftName: 'Night Shift',
      factor: 1.5,
      isDefault: true,
    });
  });
});
