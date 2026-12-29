output "bucket_id" {
  value = aws_s3_bucket.raw_invoices.id
}

output "bucket_arn" {
  value = aws_s3_bucket.raw_invoices.arn
}
