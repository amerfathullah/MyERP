import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ItemPriceListComponent } from './item-price-list.component';
import { ItemPriceService } from '../../proxy/inventory/item-price.service';
import { PriceListService } from '../../proxy/inventory/price-list.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('ItemPriceListComponent', () => {
  it('requires confirmation before deleting an item price', () => {
    const itemPriceServiceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })),
      delete: vi.fn().mockReturnValue(of(void 0)),
    };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.reject)) };

    const injector = Injector.create({
      providers: [
        { provide: ItemPriceService, useValue: itemPriceServiceMock },
        { provide: PriceListService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: ConfirmationService, useValue: confirmationMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ItemPriceListComponent());
    comp.deletePrice('ip-1');
    expect(itemPriceServiceMock.delete).not.toHaveBeenCalled();

    confirmationMock.warn.mockReturnValueOnce(of(Confirmation.Status.confirm));
    comp.deletePrice('ip-1');
    expect(itemPriceServiceMock.delete).toHaveBeenCalledWith('ip-1');
  });
});
