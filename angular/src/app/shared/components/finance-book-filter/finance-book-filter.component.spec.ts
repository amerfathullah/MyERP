import { Injector, runInInjectionContext } from '@angular/core';
import { FormControl } from '@angular/forms';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, Subject } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { FinanceBookFilterComponent } from './finance-book-filter.component';
import { FinanceBookService } from '../../../proxy/accounting/finance-book.service';

describe('FinanceBookFilterComponent', () => {
  function createComponent(getList: any) {
    const injector = Injector.create({
      providers: [
        { provide: FinanceBookService, useValue: { getList } },
        { provide: ToasterService, useValue: { error: vi.fn() } },
      ],
    });
    const comp = runInInjectionContext(injector, () => new FinanceBookFilterComponent());
    comp.control = new FormControl('');
    return comp;
  }

  const books = [{ id: 'corp', name: 'Corporate', isDefault: true }, { id: 'tax', name: 'Tax', isDefault: false }];

  it('keeps the default book apart and drops the choice when the company changes', () => {
    const getList = vi.fn().mockReturnValue(of({ items: books }));
    const comp = createComponent(getList);
    comp.companyId = 'c1';
    comp.ngOnChanges();
    expect(comp.defaultBook()?.name).toBe('Corporate');
    expect(comp.otherBooks().map(b => b.name)).toEqual(['Tax']);

    comp.control.setValue('Tax');
    comp.ngOnChanges();
    expect(getList).toHaveBeenCalledTimes(1);
    expect(comp.control.value).toBe('Tax');

    comp.companyId = 'c2';
    comp.ngOnChanges();
    expect(getList).toHaveBeenLastCalledWith(expect.objectContaining({ companyId: 'c2' }));
    expect(comp.control.value).toBe('');
  });

  it('ignores the answer for a company that is no longer selected', () => {
    const first = new Subject<any>();
    const comp = createComponent(vi.fn().mockReturnValueOnce(first).mockReturnValueOnce(of({ items: [] })));
    comp.companyId = 'c1';
    comp.ngOnChanges();
    comp.companyId = 'c2';
    comp.ngOnChanges();
    first.next({ items: books });
    expect(comp.books()).toEqual([]);
  });
});
