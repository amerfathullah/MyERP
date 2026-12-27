import { ChangeDetectorRef, DestroyRef, inject, NgZone } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';

/**
 * Keeps the layout around the calling component checked on every zone turn.
 *
 * Since Angular 22 the ABP and LeptonX layout components are OnPush. Angular then skips everything inside
 * them unless something marks them dirty, so a page that stores an HTTP reply in a plain field (not a signal)
 * never shows it, even though the page itself is Eager.
 *
 * Call it in the constructor of a component that lives inside the layout. `onUnstable` fires before the work of
 * a turn starts, so the mark is in place when Angular checks at the end of it. Marking in `onMicrotaskEmpty`
 * would come after that check and schedule another one each time.
 */
export function keepLayoutChecked(): void {
  const changeDetector = inject(ChangeDetectorRef);
  inject(NgZone)
    .onUnstable.pipe(takeUntilDestroyed(inject(DestroyRef)))
    .subscribe(() => changeDetector.markForCheck());
}
