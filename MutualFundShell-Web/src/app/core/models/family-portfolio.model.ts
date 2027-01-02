export interface QuickReturnDto {
  label: string;
  returnPercent: number;
  periodGainAmount: number;
  baseCapital?: number;
  cagrPercent?: number;
  isPositive: boolean;
  hasData: boolean;
  isPartialPeriod?: boolean;
  actualFromDate?: string;
  isHoliday?: boolean;
  holidayReason?: string | null;
}

export interface MemberSummaryDto {
  investorUserId: string;
  investorName: string;
  totalInvested: number;
  totalCurrentValue: number;
  totalGain: number;
  totalGainPercent: number;
  isGain: boolean;
  schemeCount: number;
  holdingCount: number;
  dayBefore?: QuickReturnDto | null;
  yesterday?: QuickReturnDto | null;
  thisWeek?: QuickReturnDto | null;
  oneMonth?: QuickReturnDto | null;
  oneYear?: QuickReturnDto | null;
  twoYear?: QuickReturnDto | null;
  threeYear?: QuickReturnDto | null;
  fiveYear?: QuickReturnDto | null;
  tenYear?: QuickReturnDto | null;
  progressiveDailyReturns?: QuickReturnDto[];
  holdings?: HoldingCardDto[] | null;
}

export interface FamilyOverviewDto {
  totalFamilyInvested: number;
  totalFamilyCurrentValue: number;
  totalFamilyGain: number;
  totalFamilyGainPercent: number;
  isFamilyGain: boolean;
  totalMembers: number;
  totalSchemes: number;
  equitySchemeCount: number;
  debtSchemeCount: number;
  hybridSchemeCount: number;
  familyYesterdayReturn?: QuickReturnDto | null;
  progressiveDailyReturns?: QuickReturnDto[];
  reportDate: Date;
  members: MemberSummaryDto[];
}

export interface HoldingCardDto {
  holdingId: number;
  schemeCode: string;
  schemeName: string;
  fundName: string;
  folioNumber: string;
  orderNumber: string;
  investedAmount: number;
  units: number;
  purchaseNAV: number;
  currentNAV: number;
  currentValue: number;
  gain: number;
  gainPercent: number;
  isGain: boolean;
  dayBefore?: QuickReturnDto | null;
  yesterday?: QuickReturnDto | null;
  thisWeek?: QuickReturnDto | null;
  oneMonth?: QuickReturnDto | null;
  sixMonth?: QuickReturnDto | null;
  oneYear?: QuickReturnDto | null;
  twoYear?: QuickReturnDto | null;
  threeYear?: QuickReturnDto | null;
  fiveYear?: QuickReturnDto | null;
  tenYear?: QuickReturnDto | null;
  progressiveDailyReturns?: QuickReturnDto[];
  holdings?: HoldingCardDto[] | null;
}

export interface MemberHoldingsDto {
  investorUserId: string;
  investorName: string;
  initials: string;
  totalInvested: number;
  totalCurrentValue: number;
  totalGain: number;
  totalGainPercent: number;
  isGain: boolean;
  holdings: HoldingCardDto[];
}

export interface PortfolioHistoryPointDto {
  date: string;
  invested: number;
  currentValue: number;
  profitLoss: number;
  returnPercent: number;
}

export interface PortfolioHistoryResponseDto {
  startDate?: string | null;
  endDate?: string | null;
  latestInvested: number;
  latestCurrentValue: number;
  latestProfitLoss: number;
  latestReturnPercent: number;
  isLatestProfit: boolean;
  hasCompleteNavHistory: boolean;
  pointCount: number;
  points: PortfolioHistoryPointDto[];
}

export interface AssetSplitItemDto {
  assetClass: string;
  investedAmount: number;
  currentValue: number;
  profitLoss: number;
  returnPercent: number;
  allocationPercent: number;
  schemeCount: number;
  color: string;
}

export interface PortfolioAssetSplitResponseDto {
  totalInvested: number;
  totalCurrentValue: number;
  totalProfitLoss: number;
  overallReturnPercent: number;
  totalSchemes: number;
  items: AssetSplitItemDto[];
}

export interface MarketCapSplitItemDto {
  marketCap: string;
  estimatedValue: number;
  allocationPercent: number;
  contributingSchemes: number;
  color: string;
}

export interface PortfolioMarketCapSplitResponseDto {
  equityTotalInvested: number;
  equityTotalCurrentValue: number;
  totalPortfolioCurrentValue: number;
  equitySharePercent: number;
  equitySchemeCount: number;
  items: MarketCapSplitItemDto[];
}

export interface SchemeBreakdownItemDto {
  schemeCode: string;
  schemeName: string;
  fundName: string;
  assetClass: string;
  subCategory: string;
  color: string;
  lotCount: number;
  units: number;
  investedAmount: number;
  currentValue: number;
  profitLoss: number;
  returnPercent: number;
  portfolioWeightPercent: number;
  latestNav: number;
  firstPurchaseDate: string;
}

export interface PortfolioSchemeBreakdownResponseDto {
  totalInvested: number;
  totalCurrentValue: number;
  totalProfitLoss: number;
  overallReturnPercent: number;
  totalSchemes: number;
  schemes: SchemeBreakdownItemDto[];
}

export interface SchemeComparisonSeriesDto {
  schemeCode: string;
  schemeName: string;
  assetClass: string;
  color: string;
  latestInvested: number;
  latestCurrentValue: number;
  latestProfitLoss: number;
  latestReturnPercent: number;
  returnPercents: Array<number | null>;
  currentValues: Array<number | null>;
  investedAmounts: Array<number | null>;
}

export interface PortfolioSchemeComparisonResponseDto {
  dates: string[];
  series: SchemeComparisonSeriesDto[];
}
