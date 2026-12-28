import type { MaintenancePeriodicity } from './maintenance-periodicity.enum';
import type { EntityDto, PagedAndSortedResultRequestDto } from '@abp/ng.core';

export interface CreateMaintenanceScheduleDto {
  companyId: string;
  customerId?: string | null;
  salesOrderId?: string | null;
  contactId?: string | null;
  addressId?: string | null;
  items: CreateMaintenanceScheduleItemDto[];
}

export interface CreateMaintenanceScheduleItemDto {
  itemId: string;
  serialNoId?: string | null;
  salesPersonId?: string | null;
  startDate: string;
  endDate: string;
  noOfVisits?: number | null;
  periodicity?: MaintenancePeriodicity;
}

export interface CreateMaintenanceVisitDto {
  companyId: string;
  customerId: string;
  contactId?: string | null;
  addressId?: string | null;
  visitDate: string;
  visitTime?: string | null;
  maintenanceType?: number;
  maintenanceScheduleId?: string | null;
  maintenanceScheduleDetailId?: string | null;
  warrantyClaimId?: string | null;
  customerFeedback?: string | null;
  purposes: CreateMaintenanceVisitPurposeDto[];
}

export interface CreateMaintenanceVisitPurposeDto {
  itemId: string;
  itemName?: string | null;
  serialNoId?: string | null;
  servicePersonId?: string | null;
  maintenanceScheduleDetailId?: string | null;
  workDone?: string | null;
  workDetails?: string | null;
  status?: number;
}

export interface CreateWarrantyClaimDto {
  companyId: string;
  customerId: string;
  itemId: string;
  serialNoId?: string | null;
  salesInvoiceId?: string | null;
  warrantyExpiryDate?: string | null;
  amcExpiryDate?: string | null;
  complaintDate?: string;
  complaint?: string | null;
}

export interface GetMaintenanceScheduleListDto extends PagedAndSortedResultRequestDto {
  filter?: string | null;
  companyId?: string | null;
  customerId?: string | null;
  itemId?: string | null;
  status?: number | null;
}

export interface GetMaintenanceVisitListDto extends PagedAndSortedResultRequestDto {
  filter?: string | null;
  companyId?: string | null;
  customerId?: string | null;
  maintenanceScheduleId?: string | null;
  warrantyClaimId?: string | null;
  maintenanceType?: number | null;
  completionStatus?: number | null;
}

export interface GetWarrantyClaimListDto extends PagedAndSortedResultRequestDto {
  filter?: string | null;
  companyId?: string | null;
  status?: number | null;
}

export interface MaintenanceScheduleDetailDto extends EntityDto<string> {
  maintenanceScheduleItemId?: string | null;
  itemId?: string | null;
  itemCode?: string | null;
  itemName?: string | null;
  serialNoId?: string | null;
  serialNumber?: string | null;
  scheduledDate?: string;
  actualDate?: string | null;
  salesPersonId?: string | null;
  salesPersonName?: string | null;
  status?: number;
  completionStatus?: string;
}

export interface MaintenanceScheduleDto extends EntityDto<string> {
  companyId?: string;
  scheduleNumber?: string;
  customerId?: string | null;
  customerName?: string | null;
  salesOrderId?: string | null;
  salesOrderNumber?: string | null;
  status?: number;
  startDate?: string;
  endDate?: string;
  totalVisits?: number;
  completedVisits?: number;
  serialNoOwnershipWarning?: string | null;
  items?: MaintenanceScheduleItemDto[];
  scheduleDetails?: MaintenanceScheduleDetailDto[];
}

export interface MaintenanceScheduleItemDto extends EntityDto<string> {
  itemId?: string;
  itemCode?: string | null;
  itemName?: string | null;
  serialNoId?: string | null;
  serialNumber?: string | null;
  salesPersonId?: string | null;
  salesPersonName?: string | null;
  startDate?: string;
  endDate?: string;
  noOfVisits?: number;
  periodicity?: number;
}

export interface MaintenanceScheduleSummaryDto {
  scheduleId?: string;
  totalVisits?: number;
  completedVisits?: number;
  pendingVisits?: number;
  completionPercentage?: number;
  nextScheduledDate?: string | null;
}

export interface MaintenanceVisitDto extends EntityDto<string> {
  companyId?: string;
  visitNumber?: string;
  customerId?: string;
  customerName?: string | null;
  contactId?: string | null;
  maintenanceType?: number;
  visitDate?: string;
  visitTime?: string | null;
  completionStatus?: number;
  maintenanceScheduleId?: string | null;
  maintenanceScheduleDetailId?: string | null;
  maintenanceScheduleNumber?: string | null;
  warrantyClaimId?: string | null;
  warrantyClaimNumber?: string | null;
  customerFeedback?: string | null;
  isSubmitted?: boolean;
  isCancelled?: boolean;
  purposes?: MaintenanceVisitPurposeDto[];
}

export interface MaintenanceVisitPurposeDto extends EntityDto<string> {
  itemId?: string | null;
  itemName?: string | null;
  serialNoId?: string | null;
  serialNumber?: string | null;
  workDone?: string | null;
  workDetails?: string | null;
  status?: number;
  servicePersonId?: string | null;
  servicePersonName?: string | null;
  maintenanceScheduleDetailId?: string | null;
}

export interface MaintenanceVisitSummaryDto {
  id?: string;
  visitNumber?: string;
  maintenanceType?: string;
  visitDate?: string;
  completionStatus?: number;
  customerId?: string | null;
  maintenanceScheduleId?: string | null;
  warrantyClaimId?: string | null;
  totalPurposesCount?: number;
  canSubmit?: boolean;
  canCancel?: boolean;
}

export interface MakeMaintenanceVisitInput {
  scheduleDetailId?: string | null;
  visitDate?: string | null;
  maintenanceType?: number | null;
}

export interface UpdateWarrantyClaimDto {
  customerId: string;
  itemId: string;
  serialNoId?: string | null;
  salesInvoiceId?: string | null;
  warrantyExpiryDate?: string | null;
  amcExpiryDate?: string | null;
  complaintDate?: string;
  complaint?: string | null;
}

export interface WarrantyClaimDto extends EntityDto<string> {
  companyId?: string;
  claimNumber?: string;
  customerId?: string;
  customerName?: string | null;
  itemId?: string;
  itemName?: string | null;
  serialNoId?: string | null;
  serialNumber?: string | null;
  salesInvoiceId?: string | null;
  salesInvoiceNumber?: string | null;
  warrantyExpiryDate?: string | null;
  amcExpiryDate?: string | null;
  complaintDate?: string;
  complaint?: string | null;
  resolution?: string | null;
  resolutionDate?: string | null;
  status?: number;
  isUnderWarranty?: boolean;
  warrantyAmcStatus?: string | null;
  serialNoOwnershipWarning?: string | null;
  linkedMaintenanceVisitCount?: number;
}

export interface WarrantyClaimSerialDefaultsDto {
  serialNoId?: string;
  serialNumber?: string;
  itemId?: string;
  itemName?: string | null;
  customerId?: string | null;
  customerName?: string | null;
  warrantyExpiryDate?: string | null;
  amcExpiryDate?: string | null;
  warrantyAmcStatus?: string | null;
  serialNoOwnershipWarning?: string | null;
}
