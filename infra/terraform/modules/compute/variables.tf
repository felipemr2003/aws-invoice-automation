variable "name_prefix" {
  type = string
}

variable "aws_region" {
  type = string
}

variable "api_lambda_package_path" {
  type = string
}

variable "worker_lambda_package_path" {
  type = string
}

variable "api_lambda_memory_mb" {
  type = number
}

variable "worker_lambda_memory_mb" {
  type = number
}

variable "worker_lambda_timeout_seconds" {
  type = number
}

variable "log_retention_days" {
  type = number
}

variable "alarm_sns_topic_arn" {
  type    = string
  default = ""
}

variable "lambda_kms_key_arn" {
  type    = string
  default = ""
}

variable "api_key" {
  type      = string
  sensitive = true
}

variable "admin_api_key" {
  type      = string
  sensitive = true
}

variable "bucket_id" {
  type = string
}

variable "bucket_arn" {
  type = string
}

variable "ingestion_queue_arn" {
  type = string
}

variable "ingestion_queue_url" {
  type = string
}

variable "ingestion_queue_name" {
  type = string
}

variable "dlq_arn" {
  type = string
}

variable "dlq_url" {
  type = string
}

variable "dlq_name" {
  type = string
}

variable "invoices_table_name" {
  type = string
}

variable "invoices_table_arn" {
  type = string
}

variable "batch_jobs_table_name" {
  type = string
}

variable "batch_jobs_table_arn" {
  type = string
}

variable "idempotency_table_name" {
  type = string
}

variable "idempotency_table_arn" {
  type = string
}
