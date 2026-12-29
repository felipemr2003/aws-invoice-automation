data "aws_iam_policy_document" "lambda_assume_role" {
  statement {
    effect  = "Allow"
    actions = ["sts:AssumeRole"]

    principals {
      type        = "Service"
      identifiers = ["lambda.amazonaws.com"]
    }
  }
}

# --- Worker Lambda (SQS -> S3 -> DynamoDB + DLQ) ---

resource "aws_iam_role" "worker" {
  name               = "${var.name_prefix}-worker-role"
  assume_role_policy = data.aws_iam_policy_document.lambda_assume_role.json
}

resource "aws_iam_role_policy_attachment" "worker_logs" {
  role       = aws_iam_role.worker.name
  policy_arn = "arn:aws:iam::aws:policy/service-role/AWSLambdaBasicExecutionRole"
}

data "aws_iam_policy_document" "worker_permissions" {
  statement {
    sid       = "ReadIncomingBatchesFromS3"
    effect    = "Allow"
    actions   = ["s3:GetObject"]
    resources = ["${var.bucket_arn}/incoming/*"]
  }

  statement {
    sid       = "ListIncomingPrefixForNoSuchKey404"
    effect    = "Allow"
    actions   = ["s3:ListBucket"]
    resources = [var.bucket_arn]

    condition {
      test     = "StringLike"
      variable = "s3:prefix"
      values   = ["incoming/*"]
    }
  }

  statement {
    sid       = "WriteInvoicesToDynamoDB"
    effect    = "Allow"
    actions   = ["dynamodb:PutItem"]
    resources = [var.invoices_table_arn]
  }

  statement {
    sid    = "ReadAndWriteBatchJobs"
    effect = "Allow"
    actions = [
      "dynamodb:GetItem",
      "dynamodb:PutItem"
    ]
    resources = [var.batch_jobs_table_arn]
  }

  statement {
    sid    = "ConsumeIngestionQueue"
    effect = "Allow"
    actions = [
      "sqs:ReceiveMessage",
      "sqs:DeleteMessage",
      "sqs:GetQueueAttributes"
    ]
    resources = [var.ingestion_queue_arn]
  }

  statement {
    sid       = "SendQuarantineToDlq"
    effect    = "Allow"
    actions   = ["sqs:SendMessage"]
    resources = [var.dlq_arn]
  }
}

resource "aws_iam_role_policy" "worker_inline" {
  name   = "${var.name_prefix}-worker-least-privilege"
  role   = aws_iam_role.worker.id
  policy = data.aws_iam_policy_document.worker_permissions.json
}

resource "aws_cloudwatch_log_group" "worker" {
  name              = "/aws/lambda/${var.name_prefix}-worker"
  retention_in_days = var.log_retention_days
}

resource "aws_lambda_function" "worker" {
  function_name    = "${var.name_prefix}-worker"
  role             = aws_iam_role.worker.arn
  runtime          = "dotnet10"
  architectures    = ["arm64"]
  handler          = "InvoiceAutomation.Worker::InvoiceAutomation.Worker.InvoiceBatchFunction::FunctionHandlerAsync"
  filename         = var.worker_lambda_package_path
  source_code_hash = fileexists(var.worker_lambda_package_path) ? filebase64sha256(var.worker_lambda_package_path) : null
  memory_size      = var.worker_lambda_memory_mb
  timeout          = var.worker_lambda_timeout_seconds
  kms_key_arn      = var.lambda_kms_key_arn != "" ? var.lambda_kms_key_arn : null

  environment {
    variables = {
      AwsPipeline__Region                = var.aws_region
      AwsPipeline__RawInvoicesBucketName = var.bucket_id
      AwsPipeline__InvoicesTableName     = var.invoices_table_name
      AwsPipeline__BatchJobsTableName    = var.batch_jobs_table_name
      AwsPipeline__IdempotencyTableName  = var.idempotency_table_name
      AwsPipeline__IngestionQueueName    = var.ingestion_queue_name
      AwsPipeline__IngestionQueueUrl     = var.ingestion_queue_url
      AwsPipeline__DeadLetterQueueName   = var.dlq_name
      AwsPipeline__DeadLetterQueueUrl    = var.dlq_url
    }
  }

  depends_on = [aws_cloudwatch_log_group.worker]
}

resource "aws_lambda_event_source_mapping" "sqs_to_worker" {
  event_source_arn        = var.ingestion_queue_arn
  function_name           = aws_lambda_function.worker.arn
  batch_size              = 1
  function_response_types = ["ReportBatchItemFailures"]

  scaling_config {
    maximum_concurrency = 10
  }
}

# --- API Lambda (API Gateway HTTP API -> DynamoDB / S3 / DLQ Ops) ---

resource "aws_iam_role" "api" {
  name               = "${var.name_prefix}-api-role"
  assume_role_policy = data.aws_iam_policy_document.lambda_assume_role.json
}

resource "aws_iam_role_policy_attachment" "api_logs" {
  role       = aws_iam_role.api.name
  policy_arn = "arn:aws:iam::aws:policy/service-role/AWSLambdaBasicExecutionRole"
}

data "aws_iam_policy_document" "api_permissions" {
  statement {
    sid       = "UploadIncomingBatchesToS3"
    effect    = "Allow"
    actions   = ["s3:PutObject"]
    resources = ["${var.bucket_arn}/incoming/*"]
  }

  statement {
    sid    = "DynamoDbItemReadWrite"
    effect = "Allow"
    actions = [
      "dynamodb:GetItem",
      "dynamodb:PutItem"
    ]
    resources = [
      var.invoices_table_arn,
      var.batch_jobs_table_arn,
      var.idempotency_table_arn
    ]
  }

  statement {
    sid     = "DynamoDbQueryIndexes"
    effect  = "Allow"
    actions = ["dynamodb:Query"]
    resources = [
      var.invoices_table_arn,
      "${var.invoices_table_arn}/index/*",
      var.batch_jobs_table_arn,
      "${var.batch_jobs_table_arn}/index/*"
    ]
  }

  statement {
    sid       = "EnqueueRedrivenMessages"
    effect    = "Allow"
    actions   = ["sqs:SendMessage"]
    resources = [var.ingestion_queue_arn]
  }

  statement {
    sid    = "OperateDeadLetterQueue"
    effect = "Allow"
    actions = [
      "sqs:ReceiveMessage",
      "sqs:DeleteMessage",
      "sqs:GetQueueAttributes"
    ]
    resources = [var.dlq_arn]
  }
}

resource "aws_iam_role_policy" "api_inline" {
  name   = "${var.name_prefix}-api-least-privilege"
  role   = aws_iam_role.api.id
  policy = data.aws_iam_policy_document.api_permissions.json
}

resource "aws_cloudwatch_log_group" "api" {
  name              = "/aws/lambda/${var.name_prefix}-api"
  retention_in_days = var.log_retention_days
}

resource "aws_lambda_function" "api" {
  function_name    = "${var.name_prefix}-api"
  role             = aws_iam_role.api.arn
  runtime          = "dotnet10"
  architectures    = ["arm64"]
  handler          = "InvoiceAutomation.Api"
  filename         = var.api_lambda_package_path
  source_code_hash = fileexists(var.api_lambda_package_path) ? filebase64sha256(var.api_lambda_package_path) : null
  memory_size      = var.api_lambda_memory_mb
  timeout          = 29
  kms_key_arn      = var.lambda_kms_key_arn != "" ? var.lambda_kms_key_arn : null

  environment {
    variables = {
      ASPNETCORE_ENVIRONMENT               = "Production"
      ApiSecurity__Enabled                 = "true"
      ApiSecurity__ApiKey                  = var.api_key
      ApiSecurity__AdminApiKey             = var.admin_api_key
      AwsPipeline__Region                  = var.aws_region
      AwsPipeline__RawInvoicesBucketName   = var.bucket_id
      AwsPipeline__InvoicesTableName       = var.invoices_table_name
      AwsPipeline__BatchJobsTableName      = var.batch_jobs_table_name
      AwsPipeline__IdempotencyTableName    = var.idempotency_table_name
      AwsPipeline__IngestionQueueName      = var.ingestion_queue_name
      AwsPipeline__IngestionQueueUrl       = var.ingestion_queue_url
      AwsPipeline__DeadLetterQueueName     = var.dlq_name
      AwsPipeline__DeadLetterQueueUrl      = var.dlq_url
      AwsPipeline__UseS3EventNotifications = "true"
    }
  }

  depends_on = [aws_cloudwatch_log_group.api]
}

# --- API Gateway HTTP API v2 ---

resource "aws_cloudwatch_log_group" "api_gateway" {
  name              = "/aws/apigateway/${var.name_prefix}"
  retention_in_days = var.log_retention_days
}

resource "aws_apigatewayv2_api" "http_api" {
  name          = "${var.name_prefix}-http-api"
  protocol_type = "HTTP"
}

resource "aws_apigatewayv2_integration" "api_lambda" {
  api_id                 = aws_apigatewayv2_api.http_api.id
  integration_type       = "AWS_PROXY"
  integration_uri        = aws_lambda_function.api.invoke_arn
  payload_format_version = "2.0"
}

resource "aws_apigatewayv2_route" "proxy_all" {
  api_id    = aws_apigatewayv2_api.http_api.id
  route_key = "$default"
  target    = "integrations/${aws_apigatewayv2_integration.api_lambda.id}"
}

resource "aws_apigatewayv2_stage" "default" {
  api_id      = aws_apigatewayv2_api.http_api.id
  name        = "$default"
  auto_deploy = true

  default_route_settings {
    throttling_burst_limit = 100
    throttling_rate_limit  = 50
  }

  access_log_settings {
    destination_arn = aws_cloudwatch_log_group.api_gateway.arn
    format = jsonencode({
      requestId      = "$context.requestId"
      ip             = "$context.identity.sourceIp"
      requestTime    = "$context.requestTime"
      httpMethod     = "$context.httpMethod"
      routeKey       = "$context.routeKey"
      status         = "$context.status"
      responseLength = "$context.responseLength"
      latencyMs      = "$context.integrationLatency"
    })
  }
}

resource "aws_lambda_permission" "allow_apigw" {
  statement_id  = "AllowExecutionFromAPIGateway"
  action        = "lambda:InvokeFunction"
  function_name = aws_lambda_function.api.function_name
  principal     = "apigateway.amazonaws.com"
  source_arn    = "${aws_apigatewayv2_api.http_api.execution_arn}/*/*"
}

# --- Observability: CloudWatch Alarms (DLQ + Worker Errors) ---

resource "aws_cloudwatch_metric_alarm" "dlq_messages_visible" {
  alarm_name          = "${var.name_prefix}-dlq-messages-visible"
  alarm_description   = "Triggers when one or more invoice ingestion messages land in the Dead-Letter Queue."
  comparison_operator = "GreaterThanOrEqualToThreshold"
  evaluation_periods  = 1
  metric_name         = "ApproximateNumberOfMessagesVisible"
  namespace           = "AWS/SQS"
  period              = 60
  statistic           = "Maximum"
  threshold           = 1
  treat_missing_data  = "notBreaching"
  alarm_actions       = var.alarm_sns_topic_arn != "" ? [var.alarm_sns_topic_arn] : []
  ok_actions          = var.alarm_sns_topic_arn != "" ? [var.alarm_sns_topic_arn] : []

  dimensions = {
    QueueName = var.dlq_name
  }
}

resource "aws_cloudwatch_metric_alarm" "worker_lambda_errors" {
  alarm_name          = "${var.name_prefix}-worker-errors"
  alarm_description   = "Triggers when the batch worker Lambda records invocation errors."
  comparison_operator = "GreaterThanOrEqualToThreshold"
  evaluation_periods  = 1
  metric_name         = "Errors"
  namespace           = "AWS/Lambda"
  period              = 60
  statistic           = "Sum"
  threshold           = 1
  treat_missing_data  = "notBreaching"
  alarm_actions       = var.alarm_sns_topic_arn != "" ? [var.alarm_sns_topic_arn] : []

  dimensions = {
    FunctionName = aws_lambda_function.worker.function_name
  }
}
