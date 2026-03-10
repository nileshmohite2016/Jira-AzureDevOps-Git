#!/bin/bash
# Redeploy after code changes — much faster than full deploy
set -e

ACR_NAME="ezoomcodegen"
RESOURCE_GROUP="rg-ezoom-codegen"
CONTAINER_APP_NAME="jira-codegen"
ACR_SERVER="${ACR_NAME}.azurecr.io"

echo "Building and pushing new image..."
az acr build \
  --registry $ACR_NAME \
  --image jira-codegen:latest \
  --file Dockerfile \
  .

echo "Updating container app..."
az containerapp update \
  --name $CONTAINER_APP_NAME \
  --resource-group $RESOURCE_GROUP \
  --image "${ACR_SERVER}/jira-codegen:latest"

echo "Redeployed successfully."
