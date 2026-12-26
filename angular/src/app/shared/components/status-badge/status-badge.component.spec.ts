import { describe, it, expect } from 'vitest';
import { getDocumentStatusLabel, StatusBadgeComponent } from './status-badge.component';

describe('StatusBadgeComponent', () => {
  function createComponent(status: string): StatusBadgeComponent {
    const comp = new StatusBadgeComponent();
    comp.status = status;
    return comp;
  }

  it('should return Draft config for unknown status', () => {
    const comp = createComponent('UnknownStatus');
    expect(comp.config.badgeClass).toBe('bg-secondary');
    expect(comp.config.icon).toBe('fa fa-file');
  });

  it('should return correct config for Draft', () => {
    const comp = createComponent('Draft');
    expect(comp.config.badgeClass).toBe('bg-secondary');
  });

  it('should return correct config for Posted', () => {
    const comp = createComponent('Posted');
    expect(comp.config.badgeClass).toBe('bg-success');
    expect(comp.config.icon).toBe('fa fa-check-double');
  });

  it('should return correct config for Cancelled', () => {
    const comp = createComponent('Cancelled');
    expect(comp.config.badgeClass).toBe('bg-danger');
    expect(comp.config.icon).toBe('fa fa-ban');
  });

  it('should return correct config for ToDeliverAndBill', () => {
    const comp = createComponent('ToDeliverAndBill');
    expect(comp.config.badgeClass).toBe('bg-info');
    expect(comp.config.icon).toBe('fa fa-truck');
  });

  it('should return correct config for Completed', () => {
    const comp = createComponent('Completed');
    expect(comp.config.badgeClass).toBe('bg-success');
  });

  it('should return correct config for Closed', () => {
    const comp = createComponent('Closed');
    expect(comp.config.badgeClass).toBe('bg-dark');
    expect(comp.config.icon).toBe('fa fa-lock');
  });

  it('should return correct config for Submitted', () => {
    const comp = createComponent('Submitted');
    expect(comp.config.badgeClass).toBe('bg-info');
  });

  it('should return correct config for Overdue', () => {
    const comp = createComponent('Overdue');
    expect(comp.config.badgeClass).toBe('bg-danger');
  });

  it('should return correct config for Return Issued', () => {
    const comp = createComponent('Return Issued');
    expect(comp.config.badgeClass).toBe('bg-info');
    expect(comp.config.icon).toBe('fa fa-undo');
  });

  it('should return correct config for Return', () => {
    const comp = createComponent('Return');
    expect(comp.config.badgeClass).toBe('bg-warning text-dark');
    expect(comp.config.icon).toBe('fa fa-undo');
  });

  it('should return correct config for Partially Billed', () => {
    const comp = createComponent('Partially Billed');
    expect(comp.config.badgeClass).toBe('bg-warning text-dark');
    expect(comp.config.icon).toBe('fa fa-clock');
  });

  it('should handle all document statuses without error', () => {
    const statuses = [
      'Draft', 'Submitted', 'Approved', 'Posted', 'Cancelled', 'Rejected',
      'Overdue', 'Paid', 'PartiallyPaid', 'Active', 'Inactive',
      'ToDeliverAndBill', 'ToDeliver', 'ToBill', 'Completed', 'Closed',
      'Return', 'Return Issued', 'Partially Billed'
    ];
    for (const status of statuses) {
      const comp = createComponent(status);
      expect(comp.config).toBeDefined();
      expect(comp.config.badgeClass).toBeTruthy();
      expect(comp.config.icon).toBeTruthy();
    }
  });

  it('should not throw when passed numeric or nullish status values', () => {
    const comp = new StatusBadgeComponent();
    for (const val of [0, 1, 14, null, undefined]) {
      comp.status = val;
      expect(() => comp.config).not.toThrow();
      expect(comp.config.badgeClass).toBeTruthy();
    }
  });

  it('should map numeric DocumentStatus values via getDocumentStatusLabel', () => {
    expect(getDocumentStatusLabel(0)).toBe('Draft');
    expect(getDocumentStatusLabel(1)).toBe('Submitted');
    expect(getDocumentStatusLabel(1, 'Active')).toBe('Active');
    expect(getDocumentStatusLabel(4)).toBe('Cancelled');
    expect(getDocumentStatusLabel(14)).toBe('Closed');
    expect(getDocumentStatusLabel('Posted')).toBe('Posted');
  });

  it('should map WorkOrder statuses to distinct badge configs', () => {
    expect(createComponent('Not Started').config.badgeClass).toBe('bg-secondary');
    expect(createComponent('In Process').config.badgeClass).toBe('bg-primary');
    expect(createComponent('Stopped').config.badgeClass).toBe('bg-warning text-dark');
    expect(createComponent('Stock Reserved').config.badgeClass).toBe('bg-info');
    expect(createComponent('Stock Partially Reserved').config.badgeClass).toBe('bg-warning text-dark');
  });
});
