output "invoices_table_name" {
  value = aws_dynamodb_table.invoices.name
}

output "invoices_table_arn" {
  value = aws_dynamodb_table.invoices.arn
}

output "batch_jobs_table_name" {
  value = aws_dynamodb_table.batch_jobs.name
}

output "batch_jobs_table_arn" {
  value = aws_dynamodb_table.batch_jobs.arn
}

output "idempotency_table_name" {
  value = aws_dynamodb_table.idempotency.name
}

output "idempotency_table_arn" {
  value = aws_dynamodb_table.idempotency.arn
}
