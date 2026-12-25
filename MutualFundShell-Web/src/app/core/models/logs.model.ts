export interface LogMemberOptionDto {
  userId: string;
  fullName: string;
  email: string;
  panNumber: string;
  roleName: string;
  relation: string;
}

export interface ApiRequestLogDto {
  id: number;
  traceId: string;
  timestampUtc: string;
  timestampIst: string;
  level: string;
  method: string;
  path: string;
  queryString?: string | null;
  statusCode: number;
  durationMs: number;
  actorUserId?: string | null;
  actorName?: string | null;
  targetInvestorUserId?: string | null;
  targetInvestorName?: string | null;
  errorCode?: string | null;
  message?: string | null;
  exceptionDetail?: string | null;
}

export interface ApiLogsResponseDto {
  items: ApiRequestLogDto[];
  totalCount: number;
  errorCount: number;
  warningCount: number;
  avgDurationMs: number;
}

export interface ActivityAuditLogDto {
  id: number;
  timestampUtc: string;
  timestampIst: string;
  actionType: string;
  category: string;
  actorUserId?: string | null;
  actorName?: string | null;
  targetUserId?: string | null;
  targetUserName?: string | null;
  summary: string;
  ipAddress?: string | null;
  isSuccess: boolean;
}

export interface ActivityLogsResponseDto {
  items: ActivityAuditLogDto[];
  totalCount: number;
  authCount: number;
  orderCount: number;
  adminCount: number;
}

export interface JobExecutionLogViewDto {
  id: number;
  jobName: string;
  startedAtIst: string;
  completedAtIst?: string | null;
  isSuccess: boolean;
  errorMessage?: string | null;
  elapsedSeconds: number;
  details?: string | null;
}

export interface SystemOrderCorrectionLogDto {
  id: number;
  orderId?: number | null;
  orderNumber: string;
  actionType: string;
  adminUserId: string;
  adminName: string;
  investorUserId?: string | null;
  investorName?: string | null;
  changeSummary: string;
  reason: string;
  createdAtIst: string;
}

export interface SystemLogsResponseDto {
  correctionLogs: SystemOrderCorrectionLogDto[];
  jobLogs: JobExecutionLogViewDto[];
  correctionTotal: number;
  jobTotal: number;
  failedJobCount: number;
}

export interface LogsFilterQuery {
  memberUserId?: string;
  level?: string;
  category?: string;
  search?: string;
  fromDate?: string;
  toDate?: string;
  limit?: number;
}
