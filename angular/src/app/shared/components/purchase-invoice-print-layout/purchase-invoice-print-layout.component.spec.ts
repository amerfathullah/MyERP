import { describe, it, expect } from 'vitest';
import { PurchaseInvoicePrintLayoutComponent } from './purchase-invoice-print-layout.component';

describe('PurchaseInvoicePrintLayoutComponent', () => {
  it('builds LHDN verification URL and QR URL from lhdnUuid and lhdnLongId', () => {
    const comp = new PurchaseInvoicePrintLayoutComponent();
    comp.invoice = {
      lhdnUuid: 'PI-UUID-123',
      lhdnLongId: 'PI-LONG-456',
    };

    expect(comp.getLhdnVerificationUrl()).toBe('https://myinvois.hasil.gov.my/PI-UUID-123/share/PI-LONG-456');
    expect(comp.getQrCodeUrl()).toContain(encodeURIComponent('https://myinvois.hasil.gov.my/PI-UUID-123/share/PI-LONG-456'));
  });

  it('prefers embedded data URI qrCodeUrl when provided', () => {
    const comp = new PurchaseInvoicePrintLayoutComponent();
    comp.invoice = {
      qrCodeUrl: 'data:image/png;base64,AAAA',
    };

    expect(comp.getQrCodeUrl()).toBe('data:image/png;base64,AAAA');
  });
});
