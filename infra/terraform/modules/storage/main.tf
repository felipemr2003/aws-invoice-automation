resource "aws_s3_bucket" "raw_invoices" {
  bucket = var.bucket_name
}

resource "aws_s3_bucket_public_access_block" "raw_invoices" {
  bucket = aws_s3_bucket.raw_invoices.id

  block_public_acls       = true
  block_public_policy     = true
  ignore_public_acls      = true
  restrict_public_buckets = true
}

resource "aws_s3_bucket_versioning" "raw_invoices" {
  bucket = aws_s3_bucket.raw_invoices.id

  versioning_configuration {
    status = "Enabled"
  }
}

resource "aws_s3_bucket_server_side_encryption_configuration" "raw_invoices" {
  bucket = aws_s3_bucket.raw_invoices.id

  rule {
    apply_server_side_encryption_by_default {
      sse_algorithm = "AES256"
    }
    bucket_key_enabled = true
  }
}

resource "aws_s3_bucket_lifecycle_configuration" "raw_invoices" {
  bucket = aws_s3_bucket.raw_invoices.id

  rule {
    id     = "cleanup-multipart-and-old-versions"
    status = "Enabled"

    filter {}

    abort_incomplete_multipart_upload {
      days_after_initiation = 7
    }

    noncurrent_version_expiration {
      noncurrent_days = 30
    }
  }

  rule {
    id     = "expire-raw-incoming-batches"
    status = "Enabled"

    filter {
      prefix = "incoming/"
    }

    expiration {
      days = 90
    }
  }
}

data "aws_iam_policy_document" "enforce_tls" {
  statement {
    sid     = "DenyInsecureTransport"
    effect  = "Deny"
    actions = ["s3:*"]

    principals {
      type        = "*"
      identifiers = ["*"]
    }

    resources = [
      aws_s3_bucket.raw_invoices.arn,
      "${aws_s3_bucket.raw_invoices.arn}/*"
    ]

    condition {
      test     = "Bool"
      variable = "aws:SecureTransport"
      values   = ["false"]
    }
  }
}

resource "aws_s3_bucket_policy" "enforce_tls" {
  bucket = aws_s3_bucket.raw_invoices.id
  policy = data.aws_iam_policy_document.enforce_tls.json
}
