variable "project_name" {
  description = "Short prefix for all AWS resources."
  type        = string
  default     = "aws-invoice-automation"
}

variable "environment" {
  description = "Deployment environment (dev, staging, prod)."
  type        = string
  default     = "prod"

  validation {
    condition     = contains(["dev", "staging", "prod"], var.environment)
    error_message = "Environment must be one of: dev, staging, prod."
  }
}

variable "aws_region" {
  description = "Target AWS region."
  type        = string
  default     = "us-east-1"
}

variable "api_lambda_package_path" {
  description = "Path to the published .NET 10 ZIP artifact for InvoiceAutomation.Api."
  type        = string
  default     = "../../publish/api-lambda.zip"
}

variable "worker_lambda_package_path" {
  description = "Path to the published .NET 10 ZIP artifact for InvoiceAutomation.Worker."
  type        = string
  default     = "../../publish/worker-lambda.zip"
}

variable "api_lambda_memory_mb" {
  description = "Memory allocated to the API Lambda function (MB)."
  type        = number
  default     = 512
}

variable "worker_lambda_memory_mb" {
  description = "Memory allocated to the batch worker Lambda function (MB)."
  type        = number
  default     = 512
}

variable "worker_lambda_timeout_seconds" {
  description = "Execution timeout for the batch worker Lambda function (seconds)."
  type        = number
  default     = 120
}

variable "log_retention_days" {
  description = "CloudWatch Logs retention period in days."
  type        = number
  default     = 30
}

variable "alarm_sns_topic_arn" {
  description = "Optional SNS topic ARN for CloudWatch alarm notifications."
  type        = string
  default     = ""
}

variable "lambda_kms_key_arn" {
  description = "Optional customer-managed KMS key ARN to encrypt Lambda environment variables."
  type        = string
  default     = ""
}

variable "api_key" {
  description = "Operator API key injected into the API Lambda (manage via Secrets Manager / SSM in production)."
  type        = string
  sensitive   = true
}

variable "admin_api_key" {
  description = "Admin API key for operational DLQ endpoints (manage via Secrets Manager / SSM in production)."
  type        = string
  sensitive   = true
}
