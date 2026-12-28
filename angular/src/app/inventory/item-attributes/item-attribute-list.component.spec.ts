import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ItemAttributeListComponent } from './item-attribute-list.component';
import { ItemAttributeService } from '../../proxy/inventory/item-attribute.service';

describe('ItemAttributeListComponent', () => {
  it('validates numeric range before create and surfaces API errors on addValue and delete', () => {
    const serviceMock = {
      getList: vi.fn().mockReturnValue(of([])),
      create: vi.fn().mockReturnValue(of({ id: 'attr-1' })),
      addValue: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Duplicate abbreviation' } } }))),
      delete: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Attribute in use' } } }))),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const confirmMock = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };

    const injector = Injector.create({
      providers: [
        { provide: ItemAttributeService, useValue: serviceMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: confirmMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ItemAttributeListComponent());
    comp.newName = 'Weight';
    comp.isNumeric = true;
    comp.fromRange = 10;
    comp.toRange = 10;
    comp.increment = 1;
    comp.createAttribute();

    expect(toasterMock.error).toHaveBeenCalledWith('::ValidationFailed');
    expect(serviceMock.create).not.toHaveBeenCalled();

    const valInput = { value: 'Red' } as HTMLInputElement;
    const abbrInput = { value: 'RD' } as HTMLInputElement;
    comp.addValue('attr-1', valInput, abbrInput);
    expect(toasterMock.error).toHaveBeenCalledWith('Duplicate abbreviation');

    comp.deleteAttribute('attr-1');
    expect(toasterMock.error).toHaveBeenCalledWith('Attribute in use');
  });
});
