output "api_endpoint" {
  value = aws_apigatewayv2_api.http_api.api_endpoint
}

output "api_lambda_arn" {
  value = aws_lambda_function.api.arn
}

output "worker_lambda_arn" {
  value = aws_lambda_function.worker.arn
}

output "dlq_alarm_name" {
  value = aws_cloudwatch_metric_alarm.dlq_messages_visible.alarm_name
}
