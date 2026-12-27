import { ChangeDetectionStrategy, Component, NgZone, provideZoneChangeDetection } from '@angular/core';
import { getTestBed, TestBed } from '@angular/core/testing';
import { BrowserTestingModule, platformBrowserTesting } from '@angular/platform-browser/testing';
import { afterEach, beforeAll, describe, expect, it } from 'vitest';
import { keepLayoutChecked } from './layout-refresh.util';

// vitest does not compile decorators in spec files here, so Component() is applied as a plain call.
let page: PageComponent;

class PageComponent {
  value = 'loading';
  constructor() {
    page = this;
  }
}
Component({
  selector: 'app-test-page',
  template: `{{ value }}`,
  changeDetection: ChangeDetectionStrategy.Eager,
})(PageComponent);

class RefreshingFooterComponent {
  constructor() {
    keepLayoutChecked();
  }
}
Component({
  selector: 'app-test-footer',
  template: '',
  changeDetection: ChangeDetectionStrategy.Eager,
})(RefreshingFooterComponent);

class PlainLayoutComponent {}
Component({
  template: `<app-test-page />`,
  imports: [PageComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
})(PlainLayoutComponent);

class RefreshingLayoutComponent {}
Component({
  template: `<app-test-page /><app-test-footer />`,
  imports: [PageComponent, RefreshingFooterComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
})(RefreshingLayoutComponent);

async function textAfterReply(layout: typeof PlainLayoutComponent): Promise<string> {
  TestBed.configureTestingModule({ providers: [provideZoneChangeDetection()] });
  const fixture = TestBed.createComponent(layout);
  fixture.autoDetectChanges();
  await fixture.whenStable();
  const zone = TestBed.inject(NgZone);
  await new Promise<void>(resolve =>
    zone.run(() =>
      setTimeout(() => {
        page.value = 'loaded';
        resolve();
      }),
    ),
  );
  await fixture.whenStable();
  return fixture.nativeElement.textContent.trim();
}

describe('keepLayoutChecked', () => {
  beforeAll(() => {
    getTestBed().resetTestEnvironment();
    getTestBed().initTestEnvironment(BrowserTestingModule, platformBrowserTesting());
  });

  afterEach(() => TestBed.resetTestingModule());

  it('shows a plain field set by a later task inside an OnPush layout', async () => {
    expect(await textAfterReply(RefreshingLayoutComponent)).toBe('loaded');
  });

  it('is needed: without it the page keeps its old text', async () => {
    expect(await textAfterReply(PlainLayoutComponent)).toBe('loading');
  });
});
