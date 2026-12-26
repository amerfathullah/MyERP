import type { AddProjectUserDto, CreateProjectDto, CreateProjectTaskDto, DelayedTasksSummaryReportDto, DelayedTasksSummaryRequestDto, GetProjectListDto, ProjectDto, ProjectSummaryReportDto, ProjectSummaryRequestDto, ProjectTaskDto, ProjectUserDto, ProjectWiseStockTrackingReportDto, ProjectWiseStockTrackingRequestDto, UpdateProjectDto, UpdateProjectTaskDto, UpdateProjectUserDto } from './models';
import type { ProjectTaskStatus } from './project-task-status.enum';
import { RestService, Rest } from '@abp/ng.core';
import type { PagedResultDto } from '@abp/ng.core';
import { Injectable, inject } from '@angular/core';

@Injectable({
  providedIn: 'root',
})
export class ProjectService {
  private restService = inject(RestService);
  apiName = 'Default';
  

  
  addTaskDependency = (taskId: string, dependsOnTaskId: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, ProjectTaskDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/project/task-dependency',
      params: { taskId, dependsOnTaskId },
    },
      { apiName: this.apiName,...config });
  

  
  cancel = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, ProjectDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/project/${id}/cancel`,
    },
      { apiName: this.apiName,...config });
  

  
  cancelTask = (taskId: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, ProjectTaskDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/project/cancel-task/${taskId}`,
    },
      { apiName: this.apiName,...config });
  

  
  complete = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, ProjectDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/project/${id}/complete`,
    },
      { apiName: this.apiName,...config });
  

  
  completeTask = (taskId: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, ProjectTaskDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/project/complete-task/${taskId}`,
    },
      { apiName: this.apiName,...config });
  

  
  create = (input: CreateProjectDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, ProjectDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/project',
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  createTask = (input: CreateProjectTaskDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, ProjectTaskDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/project/task',
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  createUser = (input: AddProjectUserDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, ProjectUserDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/project/user',
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  delete = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, void>({
      method: 'DELETE',
      url: `/api/app/project/${id}`,
    },
      { apiName: this.apiName,...config });
  

  
  deleteTask = (taskId: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, void>({
      method: 'DELETE',
      url: `/api/app/project/task/${taskId}`,
    },
      { apiName: this.apiName,...config });
  

  
  deleteUser = (projectUserId: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, void>({
      method: 'DELETE',
      url: `/api/app/project/user/${projectUserId}`,
    },
      { apiName: this.apiName,...config });
  

  
  duplicateProject = (sourceProjectId: string, newProjectName: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, ProjectDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/project/duplicate-project/${sourceProjectId}`,
      params: { newProjectName },
    },
      { apiName: this.apiName,...config });
  

  
  get = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, ProjectDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/project/${id}`,
    },
      { apiName: this.apiName,...config });
  

  
  getDelayedTasksSummary = (input: DelayedTasksSummaryRequestDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, DelayedTasksSummaryReportDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/project/delayed-tasks-summary',
      params: { companyId: input.companyId, projectId: input.projectId, priority: input.priority, status: input.status, fromDate: input.fromDate, toDate: input.toDate, asOfDate: input.asOfDate },
    },
      { apiName: this.apiName,...config });
  

  
  getList = (input: GetProjectListDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PagedResultDto<ProjectDto>>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/project',
      params: { status: input.status, filter: input.filter, companyId: input.companyId, sorting: input.sorting, skipCount: input.skipCount, maxResultCount: input.maxResultCount },
    },
      { apiName: this.apiName,...config });
  

  
  getProjectSummaryReport = (input: ProjectSummaryRequestDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, ProjectSummaryReportDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/project/project-summary-report',
      params: { companyId: input.companyId, status: input.status, projectTypeId: input.projectTypeId, isActive: input.isActive },
    },
      { apiName: this.apiName,...config });
  

  
  getProjectWiseStockTracking = (input: ProjectWiseStockTrackingRequestDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, ProjectWiseStockTrackingReportDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/project/project-wise-stock-tracking',
      params: { companyId: input.companyId, projectId: input.projectId, status: input.status },
    },
      { apiName: this.apiName,...config });
  

  
  getTasks = (projectId: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, ProjectTaskDto[]>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/project/tasks/${projectId}`,
    },
      { apiName: this.apiName,...config });
  

  
  removeTaskDependency = (taskId: string, dependencyId: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, ProjectTaskDto>({
      method: 'DELETE',
      headers: { Accept: 'application/json' },
      url: '/api/app/project/task-dependency',
      params: { taskId, dependencyId },
    },
      { apiName: this.apiName,...config });
  

  
  startTask = (taskId: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, ProjectTaskDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/project/start-task/${taskId}`,
    },
      { apiName: this.apiName,...config });
  

  
  update = (id: string, input: UpdateProjectDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, ProjectDto>({
      method: 'PUT',
      headers: { Accept: 'application/json' },
      url: `/api/app/project/${id}`,
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  updateTask = (taskId: string, input: UpdateProjectTaskDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, ProjectTaskDto>({
      method: 'PUT',
      headers: { Accept: 'application/json' },
      url: `/api/app/project/task/${taskId}`,
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  updateTaskStatus = (taskId: string, status: ProjectTaskStatus, config?: Partial<Rest.Config>) =>
    this.restService.request<any, ProjectTaskDto>({
      method: 'PUT',
      headers: { Accept: 'application/json' },
      url: `/api/app/project/task-status/${taskId}`,
      params: { status },
    },
      { apiName: this.apiName,...config });
  

  
  updateUser = (projectUserId: string, input: UpdateProjectUserDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, ProjectUserDto>({
      method: 'PUT',
      headers: { Accept: 'application/json' },
      url: `/api/app/project/user/${projectUserId}`,
      body: input,
    },
      { apiName: this.apiName,...config });
}
