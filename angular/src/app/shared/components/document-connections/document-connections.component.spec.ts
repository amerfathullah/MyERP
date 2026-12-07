import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, expect, it, vi } from 'vitest';
import { DocumentConnectionsComponent } from './document-connections.component';
import { DocumentConnectionsService } from '../../../proxy/core/document-connections.service';

describe('DocumentConnectionsComponent', () => {
  it('surfaces error toast and clears loading when connections load fails', () => {
    const toaster = { error: vi.fn() };
    const service = { getConnections: vi.fn(() => throwError(() => new Error('network'))) };

    const injector = Injector.create({
      providers: [
        { provide: DocumentConnectionsService, useValue: service },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const component = runInInjectionContext(injector, () => new DocumentConnectionsComponent());
    component.documentType = 'SalesOrder';
    component.documentId = 'so-1';
    component.ngOnInit();

    expect(component.loading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('::FailedToLoadData');
  });
});
