import { signalStore, withState, withMethods, patchState } from '@ngrx/signals';
import { withEntities, setAllEntities, addEntity, updateEntity, removeEntity } from '@ngrx/signals/entities';
import { rxMethod } from '@ngrx/signals/rxjs-interop';
import { inject } from '@angular/core';
import { pipe, switchMap, tap, catchError, EMPTY } from 'rxjs';
import { ToasterService } from '@abp/ng.theme.shared';
import { MaterialRequestService } from '../../proxy/purchasing/material-request.service';
import type { MaterialRequestDto } from '../../proxy/purchasing/dtos/models';
import type { PagedAndSortedResultRequestDto } from '@abp/ng.core';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

type MREntity = MaterialRequestDto & { id: string };

export const MaterialRequestStore = signalStore(
  { providedIn: 'root' },
  withState({ totalCount: 0, isLoading: false }),
  withEntities<MREntity>(),
  withMethods((store, service = inject(MaterialRequestService), toaster = inject(ToasterService)) => ({
    load: rxMethod<any>(
      pipe(
        tap(() => patchState(store, { isLoading: true })),
        switchMap((query) => service.getList(query).pipe(
          tap((result) => {
            patchState(store, setAllEntities((result.items ?? []) as MREntity[], { selectId: (e) => e.id! }));
            patchState(store, { totalCount: result.totalCount ?? 0, isLoading: false });
          }),
          catchError((err) => { patchState(store, { isLoading: false }); toaster.error(extractAbpErrorMessage(err, '::FailedToLoad')); return EMPTY; }),
        )),
      )
    ),
    create: rxMethod<any>(
      pipe(
        switchMap((input) => service.create(input).pipe(
          tap((created) => {
            patchState(store, addEntity(created as MREntity, { selectId: (e) => e.id! }));
            toaster.success('::SuccessfullyCreated');
          }),
          catchError((err) => { toaster.error(extractAbpErrorMessage(err, '::CreateFailed')); return EMPTY; }),
        )),
      )
    ),
    submitRequest: rxMethod<string>(
      pipe(
        switchMap((id) => service.submit(id).pipe(
          tap((updated) => {
            patchState(store, updateEntity({ id: updated.id!, changes: updated as MREntity }));
            toaster.success('::SuccessfullySubmitted');
          }),
          catchError((err) => { toaster.error(extractAbpErrorMessage(err, '::SubmitFailed')); return EMPTY; }),
        )),
      )
    ),
    cancelRequest: rxMethod<string>(
      pipe(
        switchMap((id) => service.cancel(id).pipe(
          tap((updated) => {
            patchState(store, updateEntity({ id: updated.id!, changes: updated as MREntity }));
            toaster.success('::SuccessfullyCancelled');
          }),
          catchError((err) => { toaster.error(extractAbpErrorMessage(err, '::CancelFailed')); return EMPTY; }),
        )),
      )
    ),
    remove: rxMethod<string>(
      pipe(
        switchMap((id) => service.delete(id).pipe(
          tap(() => { patchState(store, removeEntity(id)); toaster.success('::SuccessfullyDeleted'); }),
          catchError((err) => { toaster.error(extractAbpErrorMessage(err, '::DeleteFailed')); return EMPTY; }),
        )),
      )
    ),
  })),
);
