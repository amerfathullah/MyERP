import { signalStore, withState, withMethods, patchState } from '@ngrx/signals';
import { withEntities, setAllEntities, addEntity, updateEntity, removeEntity } from '@ngrx/signals/entities';
import { rxMethod } from '@ngrx/signals/rxjs-interop';
import { inject } from '@angular/core';
import { pipe, switchMap, tap, catchError, EMPTY } from 'rxjs';
import { ToasterService } from '@abp/ng.theme.shared';
import { ManufacturingService } from '../../proxy/controllers/manufacturing.service';
import type { BomDto } from '../../proxy/manufacturing/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

type BomEntity = BomDto & { id: string };

export const BomStore = signalStore(
  { providedIn: 'root' },
  withState({ totalCount: 0, isLoading: false }),
  withEntities<BomEntity>(),
  withMethods((store, service = inject(ManufacturingService), toaster = inject(ToasterService)) => ({
    load: rxMethod<any>(
      pipe(
        tap(() => patchState(store, { isLoading: true })),
        switchMap((query) => service.getBomList(query).pipe(
          tap((result) => {
            patchState(store, setAllEntities((result.items ?? []) as BomEntity[], { selectId: (e) => e.id! }));
            patchState(store, { totalCount: result.totalCount ?? 0, isLoading: false });
          }),
          catchError((err) => { patchState(store, { isLoading: false }); toaster.error(extractAbpErrorMessage(err, '::FailedToLoad')); return EMPTY; }),
        )),
      )
    ),
    create: rxMethod<any>(
      pipe(
        switchMap((input) => service.createBom(input).pipe(
          tap((created) => {
            patchState(store, addEntity(created as BomEntity, { selectId: (e) => e.id! }));
            toaster.success('::SuccessfullyCreated');
          }),
          catchError((err) => { toaster.error(extractAbpErrorMessage(err, '::CreateFailed')); return EMPTY; }),
        )),
      )
    ),
    update: rxMethod<{ id: string; input: any }>(
      pipe(
        switchMap(({ id, input }) => service.updateBom(id, input).pipe(
          tap((updated) => {
            patchState(store, updateEntity({ id: (updated as BomEntity).id!, changes: updated as BomEntity }));
            toaster.success('::SuccessfullyUpdated');
          }),
          catchError((err) => { toaster.error(extractAbpErrorMessage(err, '::UpdateFailed')); return EMPTY; }),
        )),
      )
    ),
    remove: rxMethod<string>(
      pipe(
        switchMap((id) => service.deleteBom(id).pipe(
          tap(() => {
            patchState(store, removeEntity(id));
            toaster.success('::SuccessfullyDeleted');
          }),
          catchError((err) => { toaster.error(extractAbpErrorMessage(err, '::DeleteFailed')); return EMPTY; }),
        )),
      )
    ),
  })),
);
