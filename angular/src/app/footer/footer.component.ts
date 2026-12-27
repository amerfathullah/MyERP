import { Component, ChangeDetectionStrategy } from '@angular/core';
import { LocalizationPipe } from '@abp/ng.core';
import { keepLayoutChecked } from '../shared/utils/layout-refresh.util';

@Component({
  selector: 'app-footer',
  standalone: true,
  imports: [LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="lpx-footbar-container end-0">
      <div class="lpx-footbar">
        <div class="lpx-footbar-copyright">
          <span>{{ currentYear }}© </span>
          <a href="https://leptontheme.com/" target="_blank">Lepton Theme</a>
          <span> by </span>
          <a href="https://volosoft.com/" target="_blank">Volosoft</a>
        </div>
        <div class="lpx-footbar-solo-links">
          <a href="#">{{ '::About' | abpLocalization }}</a>
          <a href="#">{{ '::Privacy' | abpLocalization }}</a>
          <a href="#">{{ '::Contact' | abpLocalization }}</a>
        </div>
      </div>
    </div>
  `,
})
export class FooterComponent {
  currentYear = new Date().getFullYear();

  constructor() {
    // The footer is on every page of the layout, which makes it the one place to keep pages redrawing.
    keepLayoutChecked();
  }
}
