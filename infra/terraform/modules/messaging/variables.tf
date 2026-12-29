variable "name_prefix" {
  type = string
}

variable "account_id" {
  type = string
}

variable "bucket_id" {
  type = string
}

variable "bucket_arn" {
  type = string
}

variable "worker_timeout_seconds" {
  type    = number
  default = 120
}

variable "dlq_retention_seconds" {
  type    = number
  default = 1209600
}

variable "max_receive_count" {
  type    = number
  default = 3
}
