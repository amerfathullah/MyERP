import type { AuditedEntityDto, EntityDto, PagedAndSortedResultRequestDto } from '@abp/ng.core';
import type { IssueStatus } from './issue-status.enum';
import type { AgreementStatus } from './agreement-status.enum';

export interface CreateIssueDto {
  companyId: string;
  subject: string;
  description?: string | null;
  priority?: string | null;
  issueType?: string | null;
  customerId?: string | null;
  assignedToId?: string | null;
  raisedVia?: string | null;
}

export interface UpdateIssueDto {
  subject: string;
  description?: string | null;
  priority?: string | null;
  issueType?: string | null;
  customerId?: string | null;
  assignedToId?: string | null;
  raisedVia?: string | null;
}

export interface CreateServiceDayDto {
  dayOfWeek?: any;
  startTime?: string;
  endTime?: string;
}

export interface CreateServiceLevelAgreementDto {
  companyId: string;
  name: string;
  entityType?: string | null;
  entityId?: string | null;
  holidayListId?: string | null;
  startDate?: string | null;
  endDate?: string | null;
  resolutionTimeHours?: number;
  responseTimeHours?: number;
  isDefault?: boolean;
  applyOnResolution?: boolean;
  isActive?: boolean;
  priorities?: CreateServiceLevelPriorityDto[];
  serviceDays?: CreateServiceDayDto[];
}

export interface CreateServiceLevelPriorityDto {
  priorityName: string;
  responseTimeHours?: number;
  resolutionTimeHours?: number;
  isDefault?: boolean;
}

export interface CreateUpdateIssuePriorityDto {
  name: string;
  description?: string | null;
}

export interface CreateUpdateIssueTypeDto {
  name: string;
  description?: string | null;
}

export interface FirstResponseTimeReportDto {
  rows?: FirstResponseTimeRowDto[];
  totalIssues?: number;
  overallAverageHours?: number;
}

export interface FirstResponseTimeRowDto {
  date?: string;
  issueCount?: number;
  avgFirstResponseTimeHours?: number;
}

export interface GetIssueListDto extends PagedAndSortedResultRequestDto {
  status?: IssueStatus | null;
  companyId?: string | null;
  filter?: string | null;
  priority?: string | null;
  customerId?: string | null;
}

export interface GetIssuePriorityListDto extends PagedAndSortedResultRequestDto {
  filter?: string | null;
}

export interface GetIssueTypeListDto extends PagedAndSortedResultRequestDto {
  filter?: string | null;
}

export interface GetServiceLevelAgreementListDto extends PagedAndSortedResultRequestDto {
  companyId?: string | null;
  filter?: string | null;
  isActive?: boolean | null;
  entityType?: string | null;
}

export interface IssueAnalyticsReportDto {
  basedOn?: string;
  range?: string;
  periodLabels?: string[];
  rows?: IssueAnalyticsRowDto[];
  periodTotals?: number[];
  grandTotal?: number;
}

export interface IssueAnalyticsRowDto {
  dimensionKey?: string;
  dimensionLabel?: string;
  periodCounts?: number[];
  total?: number;
}

export interface IssueDto extends AuditedEntityDto<string> {
  companyId?: string;
  subject?: string;
  description?: string | null;
  status?: IssueStatus;
  priority?: string;
  issueType?: string | null;
  customerId?: string | null;
  assignedToId?: string | null;
  raisedVia?: string | null;
  openingDate?: string;
  resolutionDate?: string | null;
  resolution?: string | null;
  firstRespondedOn?: string | null;
  totalHoldTimeSeconds?: number | null;
  actualResolutionTimeHours?: number;
  actualFirstResponseTimeHours?: number;
  isSlaBreach?: boolean;
  serviceLevelAgreementId?: string | null;
  firstResponseTime?: number | null;
  resolutionTime?: number | null;
  responseByDate?: string | null;
  resolutionByDate?: string | null;
  agreementStatus?: AgreementStatus;
  splitFromIssueId?: string | null;
}

export interface IssuePriorityDto extends AuditedEntityDto<string> {
  name?: string;
  description?: string | null;
}

export interface IssueSummaryReportDto {
  basedOn?: string;
  rows?: IssueSummaryRowDto[];
  totalIssues?: number;
  totalOpen?: number;
  totalClosed?: number;
  totalSlaFulfilled?: number;
  totalSlaFailed?: number;
}

export interface IssueSummaryRowDto {
  dimensionKey?: string;
  dimensionLabel?: string;
  openCount?: number;
  repliedCount?: number;
  onHoldCount?: number;
  closedCount?: number;
  cancelledCount?: number;
  totalIssues?: number;
  slaFailedCount?: number;
  slaFulfilledCount?: number;
  firstResponseDueCount?: number;
  resolutionDueCount?: number;
  pausedCount?: number;
  avgFirstResponseTimeHours?: number;
  avgHoldTimeHours?: number;
  avgResolutionTimeHours?: number;
}

export interface IssueTypeDto extends AuditedEntityDto<string> {
  name?: string;
  description?: string | null;
}

export interface ResetIssueSlaDto {
  resetReason: string;
  newPriority?: string | null;
  newServiceLevelAgreementId?: string | null;
}

export interface ResolveIssueDto {
  resolution?: string | null;
}

export interface SaveSupportSettingsDto {
  companyId?: string;
  trackServiceLevelAgreement?: boolean;
  allowResettingServiceLevelAgreement?: boolean;
  closeIssueAfterDays?: number | null;
}

export interface ServiceDayDto {
  id?: string;
  dayOfWeek?: any;
  startTime?: string;
  endTime?: string;
}

export interface ServiceLevelAgreementDto extends AuditedEntityDto<string> {
  companyId?: string;
  name?: string;
  entityType?: string | null;
  entityId?: string | null;
  holidayListId?: string | null;
  startDate?: string | null;
  endDate?: string | null;
  defaultPriority?: string | null;
  resolutionTimeHours?: number;
  responseTimeHours?: number;
  isDefault?: boolean;
  applyOnResolution?: boolean;
  isActive?: boolean;
  priorities?: ServiceLevelPriorityDto[];
  serviceDays?: ServiceDayDto[];
}

export interface ServiceLevelPriorityDto {
  id?: string;
  priorityName?: string;
  responseTimeHours?: number;
  resolutionTimeHours?: number;
  isDefault?: boolean;
}

export interface SplitIssueDto {
  subject: string;
}

export interface SupportHourDistributionReportDto {
  timeSlotLabels?: string[];
  rows?: SupportHourDistributionRowDto[];
  slotTotals?: number[];
  grandTotal?: number;
}

export interface SupportHourDistributionRowDto {
  date?: string;
  slotCounts?: number[];
  total?: number;
}

export interface SupportReportFilterDto {
  companyId?: string;
  fromDate?: string | null;
  toDate?: string | null;
  basedOn?: string;
  range?: string;
  status?: IssueStatus | null;
  priority?: string | null;
  customerId?: string | null;
  assignedToId?: string | null;
}

export interface SupportSettingsDto extends EntityDto<string> {
  companyId?: string;
  trackServiceLevelAgreement?: boolean;
  allowResettingServiceLevelAgreement?: boolean;
  closeIssueAfterDays?: number | null;
}
