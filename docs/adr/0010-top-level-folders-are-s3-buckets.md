# ADR-0010: Top-level virtual folders map to S3 buckets

Date: 2026-09-03 · Status: accepted

## Context

The S3 surface must map the namespace to buckets and keys. Options: top-level folders = buckets; one fixed bucket for everything; buckets as a separate namespace.

## Decision

A top-level folder ('volume') is an S3 bucket; the rest of the path is the key. Volume names must satisfy S3 bucket-name rules regardless of which API creates them.

## Consequences

- Natural for rclone remotes and per-volume placement rules; `CreateBucket` and `mkdir /x` are the same operation.
- Constraint: root cannot hold files and volume names are restricted (lowercase, 3–63 chars). Accepted as a small price for one mental model.
