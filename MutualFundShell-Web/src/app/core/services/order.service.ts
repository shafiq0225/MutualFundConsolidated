import { Injectable } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { Observable, tap } from 'rxjs';
import { environment } from '../../../environments/environment';
import { HoldingsService } from './holdings.service';
import { FamilyPortfolioService } from './family-portfolio.service';
import {
  InvestmentOrderDto,
  CreateOrderDto,
  UpdateOrderStatusDto,
  AdminEditOrderDto,
  AdminReverseOrdersDto,
  OrderCorrectionImpactDto,
  AdminEditOrderResultDto,
  AdminReverseOrdersResultDto,
  OrderCorrectionLogDto,
  PreOrderSanityCheckRequestDto,
  PreOrderSanityCheckResultDto,
  OrderSanityAuditSummaryDto,
  BulkImportPreviewResponseDto,
  BulkImportConfirmRowDto,
  BulkImportConfirmResultDto,
  BulkImportSyncCostItemDto,
  BulkImportSyncCostResultDto
} from '../models/order.model';

@Injectable({ providedIn: 'root' })
export class OrderService {
  private readonly api = `${environment.apiUrl}/api/orders`;

  constructor(
    private http: HttpClient,
    private holdingsService: HoldingsService,
    private familyService: FamilyPortfolioService
  ) {}

  private invalidatePortfolioCache(): void {
    this.holdingsService.clearCache();
    this.familyService.clearCache();
  }

  getAll(): Observable<InvestmentOrderDto[]> {
    return this.http.get<InvestmentOrderDto[]>(this.api);
  }

  getById(id: number): Observable<InvestmentOrderDto> {
    return this.http.get<InvestmentOrderDto>(`${this.api}/${id}`);
  }

  getByInvestor(userId: string): Observable<InvestmentOrderDto[]> {
    return this.http.get<InvestmentOrderDto[]>(`${this.api}/investor/${userId}`);
  }

  create(dto: CreateOrderDto): Observable<InvestmentOrderDto> {
    return this.http.post<InvestmentOrderDto>(this.api, dto).pipe(
      tap(() => this.invalidatePortfolioCache())
    );
  }

  updateStatus(id: number, dto: UpdateOrderStatusDto): Observable<InvestmentOrderDto> {
    return this.http.put<InvestmentOrderDto>(`${this.api}/${id}/status`, dto).pipe(
      tap(() => this.invalidatePortfolioCache())
    );
  }

  getCorrectionImpact(orderIds: number[]): Observable<OrderCorrectionImpactDto> {
    return this.http.post<OrderCorrectionImpactDto>(`${this.api}/correction-impact`, { orderIds });
  }

  adminEditOrder(id: number, dto: AdminEditOrderDto): Observable<AdminEditOrderResultDto> {
    return this.http.put<AdminEditOrderResultDto>(`${this.api}/${id}/admin-edit`, dto).pipe(
      tap(() => this.invalidatePortfolioCache())
    );
  }

  adminReverseOrders(dto: AdminReverseOrdersDto): Observable<AdminReverseOrdersResultDto> {
    return this.http.post<AdminReverseOrdersResultDto>(`${this.api}/admin-reverse`, dto).pipe(
      tap(() => this.invalidatePortfolioCache())
    );
  }

  getCorrectionLogs(limit = 100): Observable<OrderCorrectionLogDto[]> {
    return this.http.get<OrderCorrectionLogDto[]>(`${this.api}/correction-logs`, {
      params: { limit: limit.toString() }
    });
  }

  scanOrdersSanity(): Observable<OrderSanityAuditSummaryDto> {
    return this.http.get<OrderSanityAuditSummaryDto>(`${this.api}/sanity-audit`);
  }

  checkPreOrderSanity(dto: PreOrderSanityCheckRequestDto): Observable<PreOrderSanityCheckResultDto> {
    return this.http.post<PreOrderSanityCheckResultDto>(`${this.api}/sanity-check`, dto);
  }

  previewBulkCas(file: File, password?: string): Observable<BulkImportPreviewResponseDto> {
    const fd = new FormData();
    fd.append('file', file);
    if (password) fd.append('password', password);
    return this.http.post<BulkImportPreviewResponseDto>(`${this.api}/bulk-import/preview-cas`, fd);
  }

  confirmBulkImport(rows: BulkImportConfirmRowDto[], sourceNote?: string): Observable<BulkImportConfirmResultDto> {
    return this.http.post<BulkImportConfirmResultDto>(`${this.api}/bulk-import/confirm`, { rows, sourceNote }).pipe(
      tap(() => this.invalidatePortfolioCache())
    );
  }

  syncBulkImportCost(items: BulkImportSyncCostItemDto[], sourceNote?: string): Observable<BulkImportSyncCostResultDto> {
    return this.http.post<BulkImportSyncCostResultDto>(`${this.api}/bulk-import/sync-cost`, { items, sourceNote }).pipe(
      tap(() => this.invalidatePortfolioCache())
    );
  }
}
