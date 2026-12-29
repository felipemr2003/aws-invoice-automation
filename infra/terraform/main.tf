data "aws_caller_identity" "current" {}

locals {
  name_prefix = "${var.project_name}-${var.environment}"
}

module "storage" {
  source = "./modules/storage"

  bucket_name = "${local.name_prefix}-raw-${data.aws_caller_identity.current.account_id}"
}

module "messaging" {
  source = "./modules/messaging"

  name_prefix            = local.name_prefix
  account_id             = data.aws_caller_identity.current.account_id
  bucket_id              = module.storage.bucket_id
  bucket_arn             = module.storage.bucket_arn
  worker_timeout_seconds = var.worker_lambda_timeout_seconds
  dlq_retention_seconds  = 1209600
  max_receive_count      = 3
}

module "database" {
  source = "./modules/database"

  name_prefix = local.name_prefix
}

module "compute" {
  source = "./modules/compute"

  name_prefix                   = local.name_prefix
  aws_region                    = var.aws_region
  api_lambda_package_path       = var.api_lambda_package_path
  worker_lambda_package_path    = var.worker_lambda_package_path
  api_lambda_memory_mb          = var.api_lambda_memory_mb
  worker_lambda_memory_mb       = var.worker_lambda_memory_mb
  worker_lambda_timeout_seconds = var.worker_lambda_timeout_seconds
  log_retention_days            = var.log_retention_days
  alarm_sns_topic_arn           = var.alarm_sns_topic_arn
  lambda_kms_key_arn            = var.lambda_kms_key_arn
  api_key                       = var.api_key
  admin_api_key                 = var.admin_api_key

  bucket_id              = module.storage.bucket_id
  bucket_arn             = module.storage.bucket_arn
  ingestion_queue_arn    = module.messaging.ingestion_queue_arn
  ingestion_queue_url    = module.messaging.ingestion_queue_url
  ingestion_queue_name   = module.messaging.ingestion_queue_name
  dlq_arn                = module.messaging.dlq_arn
  dlq_url                = module.messaging.dlq_url
  dlq_name               = module.messaging.dlq_name
  invoices_table_name    = module.database.invoices_table_name
  invoices_table_arn     = module.database.invoices_table_arn
  batch_jobs_table_name  = module.database.batch_jobs_table_name
  batch_jobs_table_arn   = module.database.batch_jobs_table_arn
  idempotency_table_name = module.database.idempotency_table_name
  idempotency_table_arn  = module.database.idempotency_table_arn
}
