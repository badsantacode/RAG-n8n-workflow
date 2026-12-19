workspace {

    name "Документация предприятия: RAG / n8n"
    description "Автономный ландшафт подсистем документации предприятия (группа Documentation): AzureDevops Wiki, MkDocs Docs Generator, Платформа автоматизации процессов N8N, RAG система документации предприятия"

    properties {
        structurizr.inspection.workspace.scope ignore
        structurizr.inspection.model.softwaresystem.documentation ignore
        structurizr.inspection.model.softwaresystem.decisions ignore
        structurizr.inspection.model.element.disconnected ignore
        structurizr.inspection.model.element.noview ignore
        structurizr.inspection.model.deploymentnode.empty ignore
    }

    !identifiers hierarchical

    model {

        properties {
            structurizr.groupSeparator "/"
        }

        manager = person "Manager" "Сотрудник компании использующий NAV и B2B для работы" "Staff"

        group "Documentation" {

            wikiAzureDevops = softwareSystem "AzureDevops Wiki" {
                description "Система ведения документации Azure DevOps Wiki"

                docsRepository = container "GitHub docs repository" "Репозиторий документации Azure DevOps Wiki: General.wiki, ветка wikiMaster, раздел «База-Знаний-пользовательской-функциональности»" "Azure DevOps Git" "FileSystem"
            }

            mkdocsDocsGenerator = softwareSystem "MkDocs Docs Generator" {
                description "Система генерации HTML сайтов документации"

                mkdocs = container "MkDocs" "Генератор статического HTML-сайта документации (публикация на wiki.shate-m.by)" "MkDocs" "Service"
            }

            n8nAutomation = softwareSystem "Платформа автоматизации процессов N8N" {
                description "low-code платформа визуальной автоматизации рабочих процессов"

                n8n = container "N8N" "Движок воркфлоу автоматизации" "n8n" "Service" {
                    chat = component "Chat" "Веб-чат «База знаний Shate-M» (Chat Trigger, streaming)" "n8n Chat Trigger" "Service"
                }
            }

            aiRAG = softwareSystem "RAG система документации предприятия" {
                description "Стек RAG системы для документации предприятия"

                ollama = container "Ollama" "Сервер локального запуска LLM и моделей эмбеддингов" "Ollama" "Service" {
                    qwenChat = component "qwen3.8:27b-20k" "Чат-модель для генерации ответов (LLM)" "Ollama model" "Service"
                    qwenEmbedding = component "qwen3-embedding:0.6b-fast" "Модель эмбеддингов для векторизации документов и запросов" "Ollama model" "Service"
                }

                reranker = container "Reranker" "Сервис реранкинга результатов поиска" "FastAPI" "Service" {
                    bgeReranker = component "BAAI/bge-reranker-v2-m3" "Модель реранкинга результатов поиска" "Reranker model" "Service"
                }

                qdrant = container "Qdrant" "Векторная БД: коллекция RagDocuments (dense + sparse)" "Qdrant" "Database"

                postgres = container "Postgres Chat Memory" "Хранение истории чата (таблица RagChatMemory)" "PostgreSQL" "Database"
            }
        }

        # ==================== RELATIONSHIPS ====================

        wikiAzureDevops.docsRepository -> mkdocsDocsGenerator.mkdocs "Загрузка документации (джоба импорта)" "HTTPS"

        manager -> n8nAutomation.n8n.chat "Задаёт вопросы по базе знаний" "HTTPS"

        n8nAutomation.n8n -> wikiAzureDevops.docsRepository "Чтение документации (список файлов и содержимое .md через REST API)" "HTTPS"
        n8nAutomation.n8n -> aiRAG.ollama "Генерация ответов и эмбеддинги (Ollama API)" "HTTP"
        n8nAutomation.n8n -> aiRAG.reranker "Реранкинг результатов поиска (POST /rerank)" "HTTP"
        n8nAutomation.n8n -> aiRAG.qdrant "Хранение и гибридный поиск (коллекция RagDocuments)" "HTTP"
        n8nAutomation.n8n -> aiRAG.postgres "История чата (таблица RagChatMemory)" "PostgreSQL"
    }

    views {

        systemLandscape "DocumentationLandscape" {
            include *
        }

        systemContext wikiAzureDevops "wikiAzureDevopsContext" {
            include *
        }

        container wikiAzureDevops "wikiAzureDevopsContainers" {
            include *
        }

        systemContext mkdocsDocsGenerator "mkdocsDocsGeneratorContext" {
            include *
        }

        container mkdocsDocsGenerator "mkdocsDocsGeneratorContainers" {
            include *
        }

        systemContext n8nAutomation "n8nAutomationContext" {
            include *
        }

        container n8nAutomation "n8nAutomationContainers" {
            include *
        }

        component n8nAutomation.n8n "n8nComponents" {
            include *
        }

        systemContext aiRAG "aiRAGContext" {
            include *
        }

        container aiRAG "aiRAGContainers" {
            include *
        }

        component aiRAG.ollama "ollamaComponents" {
            include *
        }

        component aiRAG.reranker "rerankerComponents" {
            include *
        }

        styles {
            element "Infrastructure" {
                background #E8DAEF
            }

            element "External" {
                background #EBEBEB
            }

            element "OtherOurCompany" {
                background #AADDFF
            }

            element "Desktop" {
                shape Window
            }

            element "Mobile" {
                shape MobileDevicePortrait
            }

            element "Service" {
                shape RoundedBox
                background #D4EDDA
            }

            element "Database" {
                shape Cylinder
                background #FFF3CD
            }

            element "Mail Server" {
                shape RoundedBox
            }

            element "Excel" {
                shape RoundedBox
            }

            element "FileSystem" {
                shape Folder
            }

            element "Server" {
                shape RoundedBox
            }
        }
    }

}
