output "api_endpoint" {
  description = "Base URL of the API Gateway HTTP API."
  value       = module.compute.api_endpoint
}

output "raw_invoices_bucket_name" {
  description = "S3 bucket storing incoming invoice JSON batches."
  value       = module.storage.bucket_id
}

output "ingestion_queue_url" {
  description = "SQS ingestion queue URL."
  value       = module.messaging.ingestion_queue_url
}

output "dead_letter_queue_url" {
  description = "SQS dead-letter queue URL."
  value       = module.messaging.dlq_url
}

output "invoices_table_name" {
  description = "DynamoDB table storing processed invoices."
  value       = module.database.invoices_table_name
}

output "batch_jobs_table_name" {
  description = "DynamoDB table storing batch job audit records."
  value       = module.database.batch_jobs_table_name
}

output "idempotency_table_name" {
  description = "DynamoDB table storing API idempotency keys."
  value       = module.database.idempotency_table_name
}

output "dlq_alarm_name" {
  description = "CloudWatch alarm name monitoring DLQ message visibility."
  value       = module.compute.dlq_alarm_name
}
