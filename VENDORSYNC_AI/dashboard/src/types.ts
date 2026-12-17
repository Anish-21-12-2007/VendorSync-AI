export interface HealthResponse {
  status: string;
  service: string;
  hindsight_mode: string;
  hindsight_bank_id: string;
  llm_provider: string;
  chatgpt_session_active: boolean;
  chatgpt_model: string;
  cold_start_mode: boolean;
}

export type MemoryOperation = 'RECALL' | 'REFLECT' | 'RETAIN';

export type MemoryLayer =
  | 'company_data'
  | 'workflow_pref'
  | 'portal_rule'
  | 'synthesis';

export interface MemoryEvent {
  source?: string | null;
  id: string;
  timestamp: string;
  operation: MemoryOperation | string;
  layer: MemoryLayer | string;
  portal_name: string | null;
  query_or_content: string;
  result_summary: string;
  mode: string;
}

export interface MemoriesLogResponse {
  events: MemoryEvent[];
  total_events: number;
  hindsight_mode: string;
  bank_id: string;
  counts_by_operation: Record<string, number>;
}

export interface PortalMetricItem {
  portal_name: string;
  fields_mapped: number;
  missing_fields: number;
  human_questions: number;
  rejections: number;
  seconds_saved: number;
}

export interface MetricsResponse {
  portals_completed: number;
  human_questions_per_portal: number;
  rejections_per_portal: number;
  avg_seconds_saved: number;
  total_human_questions: number;
  total_rejections: number;
  total_fields_mapped: number;
  portal_breakdown: PortalMetricItem[];
}

export interface ResetDemoResponse {
  reset: boolean;
  cold_start_mode: boolean;
  hindsight_mode: string;
  seeded_memories: number;
}
